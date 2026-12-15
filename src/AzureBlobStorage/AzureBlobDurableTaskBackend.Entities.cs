// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    static readonly OrchestrationRuntimeStatus[] AllOrchestrationStatuses =
    [
        OrchestrationRuntimeStatus.Pending,
        OrchestrationRuntimeStatus.Running,
        OrchestrationRuntimeStatus.Completed,
        OrchestrationRuntimeStatus.Failed,
        OrchestrationRuntimeStatus.Terminated,
        OrchestrationRuntimeStatus.Suspended,
#pragma warning disable CS0618
        OrchestrationRuntimeStatus.ContinuedAsNew,
#pragma warning restore CS0618
    ];

    static readonly TimeSpan EntityOutboxIdleDebounce = TimeSpan.FromMilliseconds(1500);
    const int MaxEntityBatchSize = 256;
    const int MaxBacklogRangeReadBytes = 4 * 1024 * 1024;
    const int MaxClientProcessedMsgIds = 8192;

    readonly SemaphoreSlim entityTimerWakeSignal = new(0, 1);

    internal async Task SignalEntityCoreAsync(
        EntityInstanceId entityId,
        string operationName,
        string? serializedInput,
        DateTimeOffset? scheduledTimeUtc,
        CancellationToken cancellationToken)
    {
        BlobNaming.ValidateEntityId(entityId);
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        DateTimeOffset now = this.UtcNow();
        string requestId = Guid.NewGuid().ToString("N");
        string messageId = $"sig-{requestId}";
        EntityOperationSignaledEvent signaledEvent = new(
            EventId: -1,
            Timestamp: now,
            RequestId: requestId,
            Operation: operationName,
            ScheduledTime: scheduledTimeUtc,
            Input: serializedInput,
            TargetInstanceId: entityId.ToString());

        InboxMessagePayload payload = new(
            MessageId: messageId,
            Kind: MessageKinds.EntitySignal,
            TargetInstanceId: entityId.ToString(),
            Event: signaledEvent);

        ReadOnlyMemory<byte> bytes = NdjsonHistoryLogSerializer.SerializeInboxMessage(payload);
        if (bytes.Length > this.options.MaxEntityBlobSizeBytes)
        {
            throw new ArgumentException(
                $"Serialized signal payload for entity '{entityId}' ({bytes.Length} bytes) exceeds MaxEntityBlobSizeBytes ({this.options.MaxEntityBlobSizeBytes} bytes).",
                nameof(serializedInput));
        }

        int partitionId = BlobNaming.GetPartitionId(entityId.ToString(), this.options.PartitionCount);
        if (scheduledTimeUtc is { } dueUtc && dueUtc > now)
        {
            string timerBlobName = BlobNaming.EntityTimerBlobName(partitionId, dueUtc, messageId);
            await this.store.UploadBlockBlobAsync(
                timerBlobName,
                bytes,
                metadata: null,
                ifNoneMatch: false,
                cancellationToken,
                contentType: "application/json").ConfigureAwait(false);
            if (this.TryGetOwnedReadyPartition(partitionId, out _))
            {
                this.WakeEntityTimerPoller();
            }

            return;
        }

        // Route external client signals through inbox/ + WakeInboxPoller so in-process entity code calling
        // DurableEntityClient.SignalEntityAsync cannot deadlock on MaxConcurrentEntities permits.
        string inboxBlobName = BlobNaming.InboxBlobName(partitionId, now, MessageKinds.EntitySignal, requestId);
        await this.store.UploadBlockBlobAsync(
            inboxBlobName,
            bytes,
            metadata: null,
            ifNoneMatch: false,
            cancellationToken,
            contentType: "application/json").ConfigureAwait(false);
        this.TrackLocalUploadedInboxBlob(entityId.ToString(), inboxBlobName);

        if (this.TryGetOwnedReadyPartition(partitionId, out _))
        {
            this.WakeInboxPoller();
        }
    }

    internal async Task<EntityMetadata?> GetEntityCoreAsync(
        EntityInstanceId entityId,
        bool includeState,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        BlobNaming.ValidateEntityId(entityId);

        if (this.activeEntities.TryGetValue(entityId, out ActiveEntityState? cached) && !cached.IsFenced)
        {
            lock (cached.SyncRoot)
            {
                if (!cached.IsFenced && cached.IsLoaded)
                {
                    if (!cached.ExistsInStorage || (cached.SerializedState is null && cached.Lock is null))
                    {
                        return null;
                    }

                    SerializedData? data = includeState && cached.SerializedState is not null
                        ? new SerializedData(cached.SerializedState, dataConverter)
                        : null;
                    return new EntityMetadata(entityId, data)
                    {
                        LastModifiedTime = cached.LastModifiedUtc,
                        BacklogQueueSize = cached.BacklogCount,
                        LockedBy = cached.Lock?.OwnerInstanceId,
                    };
                }
            }
        }

        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        string blobName = BlobNaming.EntityBlobName(entityId);

        if (!includeState)
        {
            BlobPropertiesData? props = await this.store.GetPropertiesAsync(blobName, cancellationToken)
                .ConfigureAwait(false);
            if (props is null
                || !BlobNaming.TryReadEntityMetadataSummary(entityId, props.Metadata, out EntityMetadataSummary summary)
                || (!summary.HasState && summary.LockedBy is null))
            {
                return null;
            }

            return new EntityMetadata(entityId, state: null)
            {
                LastModifiedTime = summary.LastModifiedTime,
                BacklogQueueSize = summary.BacklogQueueSize,
                LockedBy = summary.LockedBy,
            };
        }

        BlobDownloadData? download = await this.store
            .DownloadAsync(blobName, this.options.MaxEntityBlobSizeBytes, cancellationToken)
            .ConfigureAwait(false);
        if (download is null)
        {
            return null;
        }

        EntitySnapshotPayload snapshot = EntityBlobSerializer.DeserializeSnapshot(download.Content);
        if (snapshot.State is null && snapshot.Lock is null)
        {
            return null;
        }

        SerializedData? serializedData = snapshot.State is not null
            ? new SerializedData(snapshot.State, dataConverter)
            : null;
        return new EntityMetadata(entityId, serializedData)
        {
            LastModifiedTime = snapshot.LastModifiedUtc,
            BacklogQueueSize = snapshot.BacklogCount,
            LockedBy = snapshot.Lock?.OwnerInstanceId,
        };
    }

    internal async Task<Page<EntityMetadata>> QueryEntitiesPageCoreAsync(
        EntityQuery? filter,
        string? continuationToken,
        int pageSize,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        string prefix = BlobNaming.EntityPrefixFilter(filter?.InstanceIdStartsWith);
        bool includeState = filter?.IncludeState ?? true;
        bool includeTransient = filter?.IncludeTransient ?? false;
        string? exactStartsWith = filter?.InstanceIdStartsWith;

        List<EntityMetadata> results = [];
        string? currentToken = continuationToken;

        while (results.Count < pageSize)
        {
            int fetchHint = Math.Max(pageSize - results.Count, 32);
            BlobListPageData blobPage = await this.store
                .ListBlobsPageAsync(prefix, includeMetadata: true, currentToken, fetchHint, cancellationToken)
                .ConfigureAwait(false);

            List<(EntityInstanceId EntityId, string BlobName, EntityMetadataSummary Summary)> candidates = [];
            foreach (BlobListItemData item in blobPage.Items)
            {
                if (!BlobNaming.TryParseEntityBlobName(item.Name, out EntityInstanceId entityId))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(exactStartsWith)
                    && !entityId.ToString().StartsWith(exactStartsWith, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!BlobNaming.TryReadEntityMetadataSummary(entityId, item.Metadata, out EntityMetadataSummary summary))
                {
                    continue;
                }

                if (!includeTransient && !summary.HasState)
                {
                    continue;
                }

                if (filter?.LastModifiedFrom is { } from && summary.LastModifiedTime < from)
                {
                    continue;
                }

                if (filter?.LastModifiedTo is { } to && summary.LastModifiedTime > to)
                {
                    continue;
                }

                candidates.Add((entityId, item.Name, summary));
            }

            if (!includeState)
            {
                foreach (var c in candidates)
                {
                    results.Add(new EntityMetadata(c.EntityId, state: null)
                    {
                        LastModifiedTime = c.Summary.LastModifiedTime,
                        BacklogQueueSize = c.Summary.BacklogQueueSize,
                        LockedBy = c.Summary.LockedBy,
                    });
                }
            }
            else if (candidates.Count > 0)
            {
                EntityMetadata?[] downloaded = new EntityMetadata?[candidates.Count];
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, candidates.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(16, candidates.Count),
                        CancellationToken = cancellationToken,
                    },
                    async (idx, ct) =>
                    {
                        var c = candidates[idx];
                        BlobDownloadData? dl = await this.store
                            .DownloadAsync(c.BlobName, this.options.MaxEntityBlobSizeBytes, ct)
                            .ConfigureAwait(false);
                        if (dl is null)
                        {
                            return;
                        }

                        EntitySnapshotPayload snap = EntityBlobSerializer.DeserializeSnapshot(dl.Content);
                        if (!includeTransient && snap.State is null)
                        {
                            return;
                        }

                        if (filter?.LastModifiedFrom is { } from && snap.LastModifiedUtc < from)
                        {
                            return;
                        }

                        if (filter?.LastModifiedTo is { } to && snap.LastModifiedUtc > to)
                        {
                            return;
                        }

                        SerializedData? data = snap.State is not null
                            ? new SerializedData(snap.State, dataConverter)
                            : null;
                        downloaded[idx] = new EntityMetadata(c.EntityId, data)
                        {
                            LastModifiedTime = snap.LastModifiedUtc,
                            BacklogQueueSize = snap.BacklogCount,
                            LockedBy = snap.Lock?.OwnerInstanceId,
                        };
                    }).ConfigureAwait(false);

                foreach (EntityMetadata? meta in downloaded)
                {
                    if (meta is not null)
                    {
                        results.Add(meta);
                    }
                }
            }

            currentToken = blobPage.ContinuationToken;
            if (string.IsNullOrEmpty(currentToken))
            {
                break;
            }

            if (results.Count > 0)
            {
                break;
            }
        }

        return new Page<EntityMetadata>(results, currentToken);
    }

    internal async Task<CleanEntityStorageResult> CleanEntityStorageCoreAsync(
        CleanEntityStorageRequest request,
        bool continueUntilComplete,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        int removedTotal = 0;
        int releasedTotal = 0;
        string? token = request.ContinuationToken;
        TimeSpan minRetention = this.GetEmptyEntityRetentionHorizon();
        DateTimeOffset now = this.UtcNow();
        DateTimeOffset cleanCutoff = now - minRetention;

        // Cache owner orchestration checks per (instanceId, expectedExecutionId) to avoid redundant HEADs.
        Dictionary<(string OwnerId, string? OwnerExecId), bool> ownerOrphanCache = new();

        do
        {
            BlobListPageData page = await this.store
                .ListBlobsPageAsync(BlobNaming.EntitiesPrefix, includeMetadata: true, token, pageSizeHint: 100, cancellationToken)
                .ConfigureAwait(false);

            foreach (BlobListItemData item in page.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!BlobNaming.TryParseEntityBlobName(item.Name, out EntityInstanceId entityId)
                    || !BlobNaming.TryReadEntityMetadataSummary(entityId, item.Metadata, out EntityMetadataSummary summary))
                {
                    continue;
                }

                if (request.ReleaseOrphanedLocks && !string.IsNullOrEmpty(summary.LockedBy))
                {
                    (string, string?) cacheKey = (summary.LockedBy, summary.LockOwnerExecutionId);
                    if (!ownerOrphanCache.TryGetValue(cacheKey, out bool isOrphan))
                    {
                        isOrphan = await this.IsLockOwnerOrphanedAsync(summary.LockedBy, summary.LockOwnerExecutionId, cancellationToken)
                            .ConfigureAwait(false);
                        ownerOrphanCache[cacheKey] = isOrphan;
                    }

                    if (isOrphan)
                    {
                        string? csId = summary.LockCriticalSectionId;
                        string? ownerExec = summary.LockOwnerExecutionId;
                        if (string.IsNullOrEmpty(csId))
                        {
                            // Fallback to reading snapshot if lockcs header was absent.
                            BlobDownloadData? dl = await this.store
                                .DownloadAsync(item.Name, this.options.MaxEntityBlobSizeBytes, cancellationToken)
                                .ConfigureAwait(false);
                            if (dl is not null)
                            {
                                EntitySnapshotPayload snap = EntityBlobSerializer.DeserializeSnapshot(dl.Content);
                                if (snap.Lock is { } ls && string.Equals(ls.OwnerInstanceId, summary.LockedBy, StringComparison.Ordinal))
                                {
                                    csId = ls.CriticalSectionId;
                                    ownerExec = ls.OwnerExecutionId;
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(csId))
                        {
                            await this.SendSyntheticEntityUnlockAsync(entityId, csId, summary.LockedBy, ownerExec, cancellationToken)
                                .ConfigureAwait(false);
                            releasedTotal++;
                        }
                    }
                }

                if (request.RemoveEmptyEntities
                    && summary.IsCleanable
                    && !summary.HasState
                    && summary.LockedBy is null
                    && summary.LastModifiedTime <= cleanCutoff
                    && !string.IsNullOrEmpty(item.ETag))
                {
                    try
                    {
                        bool deleted = await this.store
                            .DeleteBlobIfExistsAsync(item.Name, leaseId: null, expectedETag: item.ETag, cancellationToken)
                            .ConfigureAwait(false);
                        if (deleted)
                        {
                            if (this.activeEntities.TryGetValue(entityId, out ActiveEntityState? cached)
                                && string.Equals(cached.ETag, item.ETag, StringComparison.Ordinal))
                            {
                                this.activeEntities.TryRemove(new KeyValuePair<EntityInstanceId, ActiveEntityState>(entityId, cached));
                            }

                            removedTotal++;
                        }
                    }
                    catch (BlobLeaseFencedException)
                    {
                        // Concurrent signal modified the entity; safely skip deletion.
                    }
                }
            }

            token = page.ContinuationToken;
        }
        while (continueUntilComplete && !string.IsNullOrEmpty(token));

        return new CleanEntityStorageResult
        {
            EmptyEntitiesRemoved = removedTotal,
            OrphanedLocksReleased = releasedTotal,
            ContinuationToken = token,
        };
    }

    TimeSpan GetEmptyEntityRetentionHorizon()
    {
        TimeSpan twiceEviction = TimeSpan.FromTicks(this.options.IdleInstanceEvictionTimeout.Ticks * 2);
        return this.options.EntityDedupeRetention >= twiceEviction
            ? this.options.EntityDedupeRetention
            : twiceEviction;
    }

    async Task<bool> IsLockOwnerOrphanedAsync(
        string ownerInstanceId,
        string? ownerExecutionId,
        CancellationToken cancellationToken)
    {
        string ownerBlobName = this.GetInstanceBlobName(ownerInstanceId);
        BlobPropertiesData? props = await this.store.GetPropertiesAsync(ownerBlobName, cancellationToken)
            .ConfigureAwait(false);
        if (props is null)
        {
            return true;
        }

        if (!BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? ownerSummary))
        {
            return false;
        }

        if (this.IsLogicallyExpired(ownerSummary))
        {
            return true;
        }

        if (IsTerminal(ownerSummary.Status))
        {
            return true;
        }

        // If the orchestration instance ID was reused or ContinuedAsNew under a newer execution ID, the old lock is orphaned.
        if (!string.IsNullOrEmpty(ownerExecutionId)
            && !string.IsNullOrEmpty(ownerSummary.ExecutionId)
            && !string.Equals(ownerSummary.ExecutionId, ownerExecutionId, StringComparison.Ordinal))
        {
            return true;
        }

        // Pending, Running, and Suspended orchestrations with matching ExecutionId are live lock holders.
        return false;
    }

    async Task SendSyntheticEntityUnlockAsync(
        EntityInstanceId entityId,
        string criticalSectionId,
        string ownerInstanceId,
        string? ownerExecutionId,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = this.UtcNow();
        string msgId = $"clean-unlock-{criticalSectionId}-{Guid.NewGuid():N}";
        EntityUnlockSentEvent unlockEvent = new(
            EventId: -1,
            Timestamp: now,
            CriticalSectionId: criticalSectionId,
            ParentInstanceId: ownerInstanceId,
            TargetInstanceId: entityId.ToString())
        {
            ParentExecutionId = ownerExecutionId,
        };

        InboxMessagePayload payload = new(
            MessageId: msgId,
            Kind: MessageKinds.EntityUnlock,
            TargetInstanceId: entityId.ToString(),
            Event: unlockEvent);

        int targetPartition = BlobNaming.GetPartitionId(entityId.ToString(), this.options.PartitionCount);
        if (this.TryGetOwnedReadyPartition(targetPartition, out OwnedPartitionState ownedPart))
        {
            await this.DeliverEntityBatchToOwnedPartitionAsync(ownedPart, entityId, [payload], cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        string inboxBlobName = BlobNaming.InboxBlobName(targetPartition, now, MessageKinds.EntityUnlock, msgId);
        await this.store.UploadBlockBlobAsync(
            inboxBlobName,
            NdjsonHistoryLogSerializer.SerializeInboxMessage(payload),
            metadata: null,
            ifNoneMatch: false,
            cancellationToken,
            contentType: "application/json").ConfigureAwait(false);
        this.TrackLocalUploadedInboxBlob(entityId.ToString(), inboxBlobName);
    }

    /// <summary>
    /// Enqueues a batch of messages for one entity on an owned partition and awaits their durable commit.
    /// Separates in-flight vs. committed deduplication so a duplicate never returns before durability.
    /// </summary>
    internal async Task DeliverEntityBatchToOwnedPartitionAsync(
        OwnedPartitionState partition,
        EntityInstanceId entityId,
        IReadOnlyList<InboxMessagePayload> messages,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0)
        {
            return;
        }

        if (partition.IsFenced || this.UtcNow() >= partition.LeaseExpiresAtUtc)
        {
            throw new BlobLeaseFencedException($"Partition {partition.PartitionId} lease expired before delivering messages to '{entityId}'.");
        }

        ActiveEntityState state = this.GetOrCreateCachedEntityState(partition, entityId);
        List<Task> waiters = new(messages.Count);

        lock (state.SyncRoot)
        {
            if (state.IsFenced)
            {
                throw new BlobLeaseFencedException($"Entity '{entityId}' was fenced before message delivery.");
            }

            foreach (InboxMessagePayload msg in messages)
            {
                // Committed duplicate check (only when loaded from storage).
                if (state.IsLoaded && state.IsCommittedDuplicateLocked(msg))
                {
                    continue;
                }

                // R3: If this exact message is already in-flight, join its commit waiter rather than returning early!
                if (!string.IsNullOrEmpty(msg.MessageId)
                    && state.InFlightMessageWaiters.TryGetValue(msg.MessageId, out TaskCompletionSource? existingWaiter))
                {
                    waiters.Add(existingWaiter.Task);
                    continue;
                }

                TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!string.IsNullOrEmpty(msg.MessageId))
                {
                    state.InFlightMessageWaiters[msg.MessageId] = tcs;
                }

                PendingEntityDelivery delivery = new(msg, tcs);
                if (IsEntityControlLaneMessage(state, msg))
                {
                    state.ControlInbox.Enqueue(delivery);
                }
                else
                {
                    state.DataInbox.Enqueue(delivery);
                }

                waiters.Add(tcs.Task);
            }
        }

        if (waiters.Count == 0)
        {
            return;
        }

        this.TriggerEntityTurnLoop(state);
        await Task.WhenAll(waiters).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    static bool IsEntityControlLaneMessage(ActiveEntityState state, InboxMessagePayload msg)
    {
        if (string.Equals(msg.Kind, MessageKinds.EntityUnlock, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(msg.Kind, MessageKinds.EntityCall, StringComparison.Ordinal)
            && msg.Event is EntityOperationCalledEvent called)
        {
            if (!string.IsNullOrEmpty(called.CriticalSectionId))
            {
                return true;
            }

            if (state.Lock is { } curLock
                && string.Equals(called.ParentInstanceId, curLock.OwnerInstanceId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    ActiveEntityState GetOrCreateCachedEntityState(OwnedPartitionState partition, EntityInstanceId entityId)
    {
        while (true)
        {
            ActiveEntityState existing = this.activeEntities.GetOrAdd(
                entityId,
                id => new ActiveEntityState(
                    partition.PartitionId,
                    partition.Epoch,
                    id,
                    BlobNaming.EntityBlobName(id),
                    BlobNaming.EntityActiveBlobName(partition.PartitionId, id),
                    this.UtcNow()));

            if (!existing.IsFenced && existing.PartitionEpoch == partition.Epoch)
            {
                return existing;
            }

            this.activeEntities.TryRemove(new KeyValuePair<EntityInstanceId, ActiveEntityState>(entityId, existing));
        }
    }

    void TriggerEntityTurnLoop(ActiveEntityState state)
    {
        lock (state.SyncRoot)
        {
            if (state.IsFenced || state.IsTurnLoopScheduled)
            {
                return;
            }

            if (state.ControlInbox.Count == 0
                && state.DataInbox.Count == 0
                && !(state.IsLoaded && state.Lock is null && state.HasBacklog && !state.IsUnregisteredTypeParked))
            {
                return;
            }

            state.IsTurnLoopScheduled = true;
        }

        _ = Task.Run(() => this.DrainEntityTurnsAsync(state), CancellationToken.None);
    }

    async Task DrainEntityTurnsAsync(ActiveEntityState state)
    {
        CancellationToken stoppingToken = this.workerCts?.Token ?? this.disposeCts.Token;

        try
        {
            while (!state.IsFenced && !stoppingToken.IsCancellationRequested)
            {
                List<PendingEntityDelivery> controlBatch = [];
                List<PendingEntityDelivery> dataBatch = [];
                bool needBacklogDrain;

                lock (state.SyncRoot)
                {
                    while (state.ControlInbox.Count > 0 && controlBatch.Count < MaxEntityBatchSize)
                    {
                        controlBatch.Add(state.ControlInbox.Dequeue());
                    }

                    while (state.DataInbox.Count > 0 && dataBatch.Count < MaxEntityBatchSize)
                    {
                        dataBatch.Add(state.DataInbox.Dequeue());
                    }

                    needBacklogDrain = state.IsLoaded && state.Lock is null && state.HasBacklog && !state.IsUnregisteredTypeParked;

                    if (controlBatch.Count == 0 && dataBatch.Count == 0 && !needBacklogDrain)
                    {
                        state.IsTurnLoopScheduled = false;
                        return;
                    }
                }

                await state.EntityGate.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    if (state.IsFenced)
                    {
                        BlobLeaseFencedException fencedEx = new($"Entity '{state.EntityId}' was fenced.");
                        FailEntityDeliveries(state, controlBatch, fencedEx);
                        FailEntityDeliveries(state, dataBatch, fencedEx);
                        return;
                    }

                    await this.ProcessEntityTurnLockedAsync(state, controlBatch, dataBatch, stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (BlobLeaseFencedException fencedEx)
                {
                    this.logger.LogWarning(
                        fencedEx,
                        "Entity '{EntityId}' was fenced during turn; evicting local state.",
                        state.EntityId);
                    await this.FenceEntityAsync(state).ConfigureAwait(false);
                    FailEntityDeliveries(state, controlBatch, fencedEx);
                    FailEntityDeliveries(state, dataBatch, fencedEx);
                    return;
                }
                catch (Exception ex)
                {
                    this.logger.LogError(ex, "Unhandled error processing turn for entity '{EntityId}'.", state.EntityId);
                    FailEntityDeliveries(state, controlBatch, ex);
                    FailEntityDeliveries(state, dataBatch, ex);
                    return;
                }
                finally
                {
                    state.EntityGate.Release();
                }
            }
        }
        finally
        {
            lock (state.SyncRoot)
            {
                state.IsTurnLoopScheduled = false;
            }
        }
    }

    async Task ProcessEntityTurnLockedAsync(
        ActiveEntityState state,
        List<PendingEntityDelivery> controlBatch,
        List<PendingEntityDelivery> dataBatch,
        CancellationToken cancellationToken)
    {
        WorkerRuntimeContext? runtime = Volatile.Read(ref this.workerContext);
        if (runtime is null)
        {
            throw new BlobLeaseFencedException("Worker runtime is stopped.");
        }

        if (!this.ownedPartitions.TryGetValue(state.PartitionId, out OwnedPartitionState? partition)
            || partition.IsFenced
            || this.UtcNow() >= partition.LeaseExpiresAtUtc
            || partition.Epoch != state.PartitionEpoch)
        {
            throw new BlobLeaseFencedException($"Partition {state.PartitionId} ownership expired for entity '{state.EntityId}'.");
        }

        await this.entityConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Step 1: Lazy load entity snapshot from storage if not loaded yet.
            if (!state.IsLoaded)
            {
                await this.LoadEntitySnapshotLockedAsync(state, partition, cancellationToken).ConfigureAwait(false);
            }

            // Step 2: Re-classify any controlBatch / dataBatch items against the loaded lock state and filter committed duplicates.
            List<PendingEntityDelivery> unlockDeliveries = [];
            List<PendingEntityDelivery> ownerCallDeliveries = [];
            List<PendingEntityDelivery> revokedCallDeliveries = [];
            List<PendingEntityDelivery> generalDeliveries = [];
            List<PendingEntityDelivery> duplicateDeliveries = [];

            void Classify(PendingEntityDelivery d)
            {
                if (state.IsCommittedDuplicateLocked(d.Message))
                {
                    duplicateDeliveries.Add(d);
                    return;
                }

                if (string.Equals(d.Message.Kind, MessageKinds.EntityUnlock, StringComparison.Ordinal))
                {
                    unlockDeliveries.Add(d);
                    return;
                }

                // H6 #2: Auto-heal orphaned lock from an older execution of the same orchestration instance ID.
                if (state.Lock is { } activeLock)
                {
                    (string? incomingOwner, string? incomingExec) = ExtractSenderOrchestration(d.Message);
                    if (!string.IsNullOrEmpty(incomingOwner)
                        && string.Equals(incomingOwner, activeLock.OwnerInstanceId, StringComparison.Ordinal)
                        && !string.IsNullOrEmpty(incomingExec)
                        && !string.IsNullOrEmpty(activeLock.OwnerExecutionId)
                        && !string.Equals(incomingExec, activeLock.OwnerExecutionId, StringComparison.Ordinal))
                    {
                        state.Lock = null;
                    }
                }

                if (string.Equals(d.Message.Kind, MessageKinds.EntityCall, StringComparison.Ordinal)
                    && d.Message.Event is EntityOperationCalledEvent called)
                {
                    if (!string.IsNullOrEmpty(called.CriticalSectionId))
                    {
                        if (state.Lock is { } curLock
                            && string.Equals(curLock.CriticalSectionId, called.CriticalSectionId, StringComparison.Ordinal)
                            && string.Equals(curLock.OwnerInstanceId, called.ParentInstanceId, StringComparison.Ordinal)
                            && (string.IsNullOrEmpty(curLock.OwnerExecutionId)
                                || string.IsNullOrEmpty(called.ParentExecutionId)
                                || string.Equals(curLock.OwnerExecutionId, called.ParentExecutionId, StringComparison.Ordinal)))
                        {
                            ownerCallDeliveries.Add(d);
                            return;
                        }

                        // Call carries a CriticalSectionId that does not match the currently held lock:
                        // either the section was revoked/unlocked or it belongs to an expired section.
                        revokedCallDeliveries.Add(d);
                        return;
                    }

                    if (state.Lock is { } lockNoCs
                        && string.Equals(lockNoCs.OwnerInstanceId, called.ParentInstanceId, StringComparison.Ordinal)
                        && (string.IsNullOrEmpty(lockNoCs.OwnerExecutionId)
                            || string.IsNullOrEmpty(called.ParentExecutionId)
                            || string.Equals(lockNoCs.OwnerExecutionId, called.ParentExecutionId, StringComparison.Ordinal)))
                    {
                        ownerCallDeliveries.Add(d);
                        return;
                    }
                }

                generalDeliveries.Add(d);
            }

            foreach (PendingEntityDelivery d in controlBatch)
            {
                Classify(d);
            }

            foreach (PendingEntityDelivery d in dataBatch)
            {
                Classify(d);
            }

            // Settle already-committed duplicates immediately (their earlier commit is already durable).
            CompleteEntityDeliveries(state, duplicateDeliveries);

            DateTimeOffset now = this.UtcNow();
            bool stateDirty = false;
            List<PendingEntityDelivery> deliveriesToSettleOnCommit = [];
            List<OutboxMessageRecord> newOutboxMessages = [];
            List<string> backlogBlobsToDeleteAfterCommit = [];

            // Step 3: Process revoked critical-section calls (fail cleanly without executing as ordinary work).
            foreach (PendingEntityDelivery d in revokedCallDeliveries)
            {
                if (d.Message.Event is EntityOperationCalledEvent called && !string.IsNullOrEmpty(called.ParentInstanceId))
                {
                    TaskFailureDetails revokedFailure = new(
                        ErrorType: "LockRevoked",
                        ErrorMessage: $"Entity '{state.EntityId}' is not locked by critical section '{called.CriticalSectionId}'.",
                        StackTrace: null,
                        InnerFailure: null,
                        Properties: null,
                        IsNonRetriable: true);
                    newOutboxMessages.Add(CreateEntityCallResponseOutbox(
                        state,
                        called.ParentInstanceId,
                        called.ParentExecutionId,
                        called.RequestId,
                        new EntityOperationResult(FailureDetails: revokedFailure),
                        now));
                }

                state.RecordReceiptInMemory(d.Message, now);
                deliveriesToSettleOnCommit.Add(d);
                stateDirty = true;
            }

            // Step 4: Execute lock-owner calls (if any) BEFORE applying unlocks from the same poll!
            if (ownerCallDeliveries.Count > 0)
            {
                await this.ExecuteEntityOperationDeliveriesAsync(
                    runtime,
                    state,
                    ownerCallDeliveries,
                    newOutboxMessages,
                    now,
                    cancellationToken).ConfigureAwait(false);
                deliveriesToSettleOnCommit.AddRange(ownerCallDeliveries);
                stateDirty = true;
            }

            // Step 5: Apply unlocks (Control Lane).
            foreach (PendingEntityDelivery d in unlockDeliveries)
            {
                if (d.Message.Event is EntityUnlockSentEvent unlockEv)
                {
                    if (state.Lock is { } curLock
                        && string.Equals(curLock.CriticalSectionId, unlockEv.CriticalSectionId, StringComparison.Ordinal)
                        && (string.IsNullOrEmpty(unlockEv.ParentInstanceId)
                            || string.Equals(curLock.OwnerInstanceId, unlockEv.ParentInstanceId, StringComparison.Ordinal))
                        && (string.IsNullOrEmpty(unlockEv.ParentExecutionId)
                            || string.IsNullOrEmpty(curLock.OwnerExecutionId)
                            || string.Equals(curLock.OwnerExecutionId, unlockEv.ParentExecutionId, StringComparison.Ordinal)))
                    {
                        state.Lock = null;
                    }
                    else
                    {
                        // H6: Record unlock tombstone only when unlock arrives for a section not currently held.
                        string tombKey = FormatUnlockTombstoneKey(unlockEv.ParentInstanceId, unlockEv.ParentExecutionId, unlockEv.CriticalSectionId);
                        state.UnlockTombstones[tombKey] = now;
                    }

                    state.RecordReceiptInMemory(d.Message, now);
                    deliveriesToSettleOnCommit.Add(d);
                    stateDirty = true;
                }
            }

            // Step 6: If unlocked and backlog exists, drain a batch from the Append Blob backlog first (strict FIFO).
            if (state.Lock is null && state.HasBacklog && !state.IsUnregisteredTypeParked)
            {
                bool drained = await this.DrainEntityBacklogChunkLockedAsync(
                    runtime,
                    state,
                    newOutboxMessages,
                    backlogBlobsToDeleteAfterCommit,
                    now,
                    cancellationToken).ConfigureAwait(false);
                if (drained)
                {
                    stateDirty = true;
                }
            }

            // Step 7: Process general data-lane deliveries (signals, non-owner calls, lock requests).
            List<PendingEntityDelivery> deliveriesToSpill = [];
            if (generalDeliveries.Count > 0)
            {
                if (state.IsUnregisteredTypeParked)
                {
                    TaskFailureDetails notFound = new(
                        ErrorType: "EntityTaskNotFound",
                        ErrorMessage: $"No entity task named '{state.EntityId.Name}' was found.",
                        StackTrace: null,
                        InnerFailure: null,
                        Properties: null,
                        IsNonRetriable: true);
                    foreach (PendingEntityDelivery d in generalDeliveries)
                    {
                        if (d.Message.Event is EntityOperationCalledEvent call && !string.IsNullOrEmpty(call.ParentInstanceId))
                        {
                            newOutboxMessages.Add(CreateEntityCallResponseOutbox(
                                state,
                                call.ParentInstanceId,
                                call.ParentExecutionId,
                                call.RequestId,
                                new EntityOperationResult(FailureDetails: notFound),
                                now));
                            state.RecordReceiptInMemory(d.Message, now);
                            deliveriesToSettleOnCommit.Add(d);
                            stateDirty = true;
                        }
                        else
                        {
                            deliveriesToSpill.Add(d);
                        }
                    }
                }
                else if (state.Lock is not null || state.HasBacklog)
                {
                    deliveriesToSpill.AddRange(generalDeliveries);
                }
                else
                {
                    // Take consecutive operations up to the first non-canceled EntityLockRequest.
                    List<PendingEntityDelivery> immediateOps = [];
                    int idx = 0;
                    for (; idx < generalDeliveries.Count; idx++)
                    {
                        PendingEntityDelivery d = generalDeliveries[idx];
                        if (string.Equals(d.Message.Kind, MessageKinds.EntityLockRequest, StringComparison.Ordinal))
                        {
                            break;
                        }

                        immediateOps.Add(d);
                    }

                    if (immediateOps.Count > 0)
                    {
                        bool parked = await this.ExecuteEntityOperationDeliveriesAsync(
                            runtime,
                            state,
                            immediateOps,
                            newOutboxMessages,
                            now,
                            cancellationToken).ConfigureAwait(false);
                        if (parked)
                        {
                            // Entity type is unregistered: signals must be parked in backlog; calls already got EntityTaskNotFound replies.
                            foreach (PendingEntityDelivery op in immediateOps)
                            {
                                if (string.Equals(op.Message.Kind, MessageKinds.EntitySignal, StringComparison.Ordinal))
                                {
                                    deliveriesToSpill.Add(op);
                                }
                                else
                                {
                                    deliveriesToSettleOnCommit.Add(op);
                                }
                            }

                            stateDirty = true;
                        }
                        else
                        {
                            deliveriesToSettleOnCommit.AddRange(immediateOps);
                            stateDirty = true;
                        }
                    }

                    // If stopped at a lock request and still unlocked, acquire the lock (unless tombstoned).
                    while (idx < generalDeliveries.Count && state.Lock is null && !state.HasBacklog && !state.IsUnregisteredTypeParked)
                    {
                        PendingEntityDelivery d = generalDeliveries[idx];
                        if (!string.Equals(d.Message.Kind, MessageKinds.EntityLockRequest, StringComparison.Ordinal))
                        {
                            break;
                        }

                        idx++;
                        state.RecordReceiptInMemory(d.Message, now);
                        deliveriesToSettleOnCommit.Add(d);
                        stateDirty = true;

                        if (d.Message.Event is EntityLockRequestedEvent lockEv)
                        {
                            if (TryAcquireEntityLockInMemory(state, lockEv, newOutboxMessages, now))
                            {
                                break;
                            }
                        }
                    }

                    // Any remaining messages after acquiring the lock spill to the Append Blob backlog.
                    for (; idx < generalDeliveries.Count; idx++)
                    {
                        deliveriesToSpill.Add(generalDeliveries[idx]);
                    }
                }
            }

            // Step 8: Spill blocked messages to per-entity Append Blob backlog (1 AppendBlock for entire poll!).
            List<PendingEntityDelivery> spilledDeliveries = [];
            if (deliveriesToSpill.Count > 0)
            {
                bool hasBacklogChanged = await this.SpillDeliveriesToBacklogLockedAsync(
                    state,
                    deliveriesToSpill,
                    spilledDeliveries,
                    newOutboxMessages,
                    deliveriesToSettleOnCommit,
                    now,
                    cancellationToken).ConfigureAwait(false);
                if (hasBacklogChanged || newOutboxMessages.Count > 0)
                {
                    stateDirty = true;
                }
            }

            // Step 9: Commit entity snapshot atomically (if dirty), THEN settle waiters and deliver outbox.
            if (stateDirty)
            {
                await this.CommitEntitySnapshotLockedAsync(state, newOutboxMessages, now, cancellationToken)
                    .ConfigureAwait(false);
            }

            CompleteEntityDeliveries(state, deliveriesToSettleOnCommit);
            CompleteEntityDeliveries(state, spilledDeliveries);

            foreach (string oldBacklog in backlogBlobsToDeleteAfterCommit)
            {
                _ = this.store.DeleteBlobIfExistsAsync(oldBacklog, leaseId: null, expectedETag: null, CancellationToken.None);
            }

            if (newOutboxMessages.Count > 0 || !state.UndeliveredOutbox.IsEmpty)
            {
                this.TriggerEntityOutboxDeliveryLoop(state);
            }

            // If unlocked and still has backlog (multi-chunk drain), schedule next turn.
            if (state.Lock is null && state.HasBacklog && !state.IsUnregisteredTypeParked)
            {
                this.TriggerEntityTurnLoop(state);
            }
        }
        finally
        {
            this.entityConcurrency.Release();
        }
    }

    async Task LoadEntitySnapshotLockedAsync(
        ActiveEntityState state,
        OwnedPartitionState partition,
        CancellationToken cancellationToken)
    {
        BlobDownloadData? download = await this.store
            .DownloadAsync(state.BlobName, this.options.MaxEntityBlobSizeBytes, cancellationToken)
            .ConfigureAwait(false);

        if (download is null)
        {
            state.ExistsInStorage = false;
            state.ETag = null;
            state.IsLoaded = true;
            state.LastActivityUtc = this.UtcNow();
            return;
        }

        long existingEpoch = BlobNaming.ReadEpoch(download.Metadata);
        if (existingEpoch > partition.Epoch)
        {
            this.logger.LogWarning(
                "Detected higher epoch ({ExistingEpoch} > {LocalEpoch}) on entity '{EntityId}'; fencing stale partition {PartitionId}.",
                existingEpoch,
                partition.Epoch,
                state.EntityId,
                partition.PartitionId);
            await this.ReleaseOwnedPartitionAsync(partition.PartitionId, releaseLeaseInStorage: false)
                .ConfigureAwait(false);
            throw new BlobLeaseFencedException($"Entity '{state.EntityId}' belongs to higher epoch {existingEpoch}.");
        }

        EntitySnapshotPayload snapshot = EntityBlobSerializer.DeserializeSnapshot(download.Content);
        state.ApplyLoadedSnapshot(snapshot, download.ETag, this.UtcNow());

        // H3(b): If any stored outbox entry has an older epoch than our partition, check if an active marker
        // exists (a zombie may have written after our partition scan) and replay undelivered outbox safely.
        if (snapshot.Outbox.Count > 0)
        {
            bool hasOlderEpochOutbox = false;
            foreach (OutboxMessageRecord msg in snapshot.Outbox)
            {
                if (msg.SourceEpoch > 0 && msg.SourceEpoch < partition.Epoch)
                {
                    hasOlderEpochOutbox = true;
                    break;
                }
            }

            if (hasOlderEpochOutbox)
            {
                BlobPropertiesData? markerProps = await this.store
                    .GetPropertiesAsync(state.ActiveBlobName, cancellationToken)
                    .ConfigureAwait(false);
                if (markerProps is not null)
                {
                    // Adopt marker (bump ETag) and queue stored outbox for delivery!
                    state.ActiveBlobETag = await this.store.UploadBlockBlobAsync(
                        state.ActiveBlobName,
                        ReadOnlyMemory<byte>.Empty,
                        metadata: null,
                        ifNoneMatch: false,
                        cancellationToken).ConfigureAwait(false);
                    foreach (OutboxMessageRecord msg in snapshot.Outbox)
                    {
                        state.UndeliveredOutbox[msg.MessageId] = msg;
                    }

                    this.TriggerEntityOutboxDeliveryLoop(state);
                }
            }
        }
    }

    /// <summary>
    /// Executes a batch of immediate entity operations via <see cref="TaskEntityExecutor"/>.
    /// Returns <c>true</c> if the entity type is unregistered (in which case calls already got failure replies
    /// and signals should be parked in the backlog for rolling deployments).
    /// </summary>
    async Task<bool> ExecuteEntityOperationDeliveriesAsync(
        WorkerRuntimeContext runtime,
        ActiveEntityState state,
        List<PendingEntityDelivery> deliveries,
        List<OutboxMessageRecord> newOutboxMessages,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<EntityOperationRequest> opRequests = new(deliveries.Count);
        foreach (PendingEntityDelivery d in deliveries)
        {
            switch (d.Message.Event)
            {
                case EntityOperationSignaledEvent sig:
                    opRequests.Add(new EntityOperationRequest(sig.Operation, sig.RequestId, sig.Input));
                    break;
                case EntityOperationCalledEvent call:
                    opRequests.Add(new EntityOperationRequest(call.Operation, call.RequestId, call.Input));
                    break;
                default:
                    throw new InvalidDataException($"Unexpected event type '{d.Message.Event?.GetType().Name}' for entity operation.");
            }
        }

        string? previousState = state.SerializedState;
        await using AsyncServiceScope scope = runtime.Services.CreateAsyncScope();
        if (!runtime.Factory.TryCreateEntity(new TaskName(state.EntityId.Name), scope.ServiceProvider, out ITaskEntity? entity)
            || entity is null)
        {
            TaskFailureDetails notFound = new(
                ErrorType: "EntityTaskNotFound",
                ErrorMessage: $"No entity task named '{state.EntityId.Name}' was found.",
                StackTrace: null,
                InnerFailure: null,
                Properties: null,
                IsNonRetriable: true);

            bool anySignal = false;
            foreach (PendingEntityDelivery d in deliveries)
            {
                if (d.Message.Event is EntityOperationCalledEvent call && !string.IsNullOrEmpty(call.ParentInstanceId))
                {
                    newOutboxMessages.Add(CreateEntityCallResponseOutbox(
                        state,
                        call.ParentInstanceId,
                        call.ParentExecutionId,
                        call.RequestId,
                        new EntityOperationResult(FailureDetails: notFound),
                        now));
                    state.RecordReceiptInMemory(d.Message, now);
                }
                else
                {
                    anySignal = true;
                }
            }

            if (anySignal)
            {
                state.IsUnregisteredTypeParked = true;
                this.logger.LogWarning(
                    "Entity type '{EntityName}' is not registered on worker '{WorkerId}'; parking signal(s) in backlog for '{EntityId}'.",
                    state.EntityId.Name,
                    this.workerId,
                    state.EntityId);
            }

            return anySignal;
        }

        TaskEntityExecutor executor = new(
            runtime.WorkerOptions.DataConverter,
            runtime.LoggerFactory,
            runtime.ExceptionPropertiesProvider);

        EntityBatchRequest batchRequest = new(state.EntityId, previousState, opRequests);
        EntityBatchResult batchResult = await executor.ExecuteBatchAsync(batchRequest, entity).ConfigureAwait(false);

        if (batchResult.FailureDetails is not null)
        {
            // Framework-level failure: fail calls without mutating state.
            foreach (PendingEntityDelivery d in deliveries)
            {
                if (d.Message.Event is EntityOperationCalledEvent call && !string.IsNullOrEmpty(call.ParentInstanceId))
                {
                    newOutboxMessages.Add(CreateEntityCallResponseOutbox(
                        state,
                        call.ParentInstanceId,
                        call.ParentExecutionId,
                        call.RequestId,
                        new EntityOperationResult(FailureDetails: batchResult.FailureDetails),
                        now));
                }

                state.RecordReceiptInMemory(d.Message, now);
            }

            return false;
        }

        // Opus #11: Guard against entity state exceeding MaxEntityBlobSizeBytes (with headroom for metadata/outbox).
        long stateByteBudget = Math.Max(32 * 1024L, this.options.MaxEntityBlobSizeBytes - (64 * 1024L));
        if (batchResult.EntityState is not null
            && System.Text.Encoding.UTF8.GetByteCount(batchResult.EntityState) > stateByteBudget)
        {
            TaskFailureDetails tooLarge = new(
                ErrorType: "EntityStateTooLarge",
                ErrorMessage: $"Serialized state for entity '{state.EntityId}' exceeds MaxEntityBlobSizeBytes ({this.options.MaxEntityBlobSizeBytes} bytes).",
                StackTrace: null,
                InnerFailure: null,
                Properties: null,
                IsNonRetriable: true);

            state.SerializedState = previousState;
            foreach (PendingEntityDelivery d in deliveries)
            {
                if (d.Message.Event is EntityOperationCalledEvent call && !string.IsNullOrEmpty(call.ParentInstanceId))
                {
                    newOutboxMessages.Add(CreateEntityCallResponseOutbox(
                        state,
                        call.ParentInstanceId,
                        call.ParentExecutionId,
                        call.RequestId,
                        new EntityOperationResult(FailureDetails: tooLarge),
                        now));
                }

                state.RecordReceiptInMemory(d.Message, now);
            }

            return false;
        }

        state.SerializedState = batchResult.EntityState;
        state.LastModifiedUtc = now;

        for (int i = 0; i < deliveries.Count; i++)
        {
            PendingEntityDelivery d = deliveries[i];
            state.RecordReceiptInMemory(d.Message, now);

            if (i < batchResult.Results.Count
                && d.Message.Event is EntityOperationCalledEvent call
                && !string.IsNullOrEmpty(call.ParentInstanceId))
            {
                newOutboxMessages.Add(CreateEntityCallResponseOutbox(
                    state,
                    call.ParentInstanceId,
                    call.ParentExecutionId,
                    call.RequestId,
                    batchResult.Results[i],
                    now));
            }
        }

        foreach (EntityOperationAction action in batchResult.Actions)
        {
            switch (action)
            {
                case SendSignalEntityAction sigAction:
                    EntityInstanceId targetId = EntityInstanceId.FromString(sigAction.InstanceId);
                    BlobNaming.ValidateEntityId(targetId);
                    long sigSeq = ++state.OutboxSequence;
                    DateTimeOffset sigTs = state.AllocateMonotonicOutboxTimestamp(now);
                    string sigReqId = Guid.NewGuid().ToString("N");
                    EntityOperationSignaledEvent sigEv = new(
                        EventId: -1,
                        Timestamp: sigTs,
                        RequestId: sigReqId,
                        Operation: sigAction.Name,
                        ScheduledTime: sigAction.ScheduledTime,
                        Input: sigAction.Input,
                        TargetInstanceId: targetId.ToString());
                    newOutboxMessages.Add(new OutboxMessageRecord(
                        MessageId: $"{state.SenderKey}-{sigSeq:D10}-sig",
                        Kind: MessageKinds.EntitySignal,
                        TargetInstanceId: targetId.ToString(),
                        Event: sigEv)
                    {
                        SenderKey = state.SenderKey,
                        SenderSequence = sigSeq,
                        SourceEpoch = state.PartitionEpoch,
                    });
                    break;

                case StartNewOrchestrationEntityAction startAction:
                    BlobNaming.ValidateInstanceId(startAction.InstanceId);
                    long startSeq = ++state.OutboxSequence;
                    DateTimeOffset startTs = state.AllocateMonotonicOutboxTimestamp(now);
                    // R2 / C2: Freeze preassignedExecutionId at entity commit + deduplicate against ALL statuses so
                    // redelivery never resets a completed/failed orchestration!
                    string frozenExecId = Guid.NewGuid().ToString("N");
                    ExecutionStartedEvent startEv = new(
                        EventId: -1,
                        Timestamp: startTs,
                        Name: startAction.Name,
                        Version: startAction.Version ?? string.Empty,
                        Input: startAction.Input,
                        OrchestrationInstance: new OrchestrationInstance(startAction.InstanceId, frozenExecId),
                        ParentInstance: null,
                        ScheduledStartTimestamp: startAction.ScheduledStartTime,
                        ParentTraceContext: startAction.ParentTraceContext,
                        Tags: startAction.Tags);
                    newOutboxMessages.Add(new OutboxMessageRecord(
                        MessageId: $"{state.SenderKey}-{startSeq:D10}-start",
                        Kind: MessageKinds.StartOrchestration,
                        TargetInstanceId: startAction.InstanceId,
                        StartEvent: startEv)
                    {
                        SenderKey = state.SenderKey,
                        SenderSequence = startSeq,
                        DedupeStatuses = AllOrchestrationStatuses,
                        SourceEpoch = state.PartitionEpoch,
                    });
                    break;
            }
        }

        return false;
    }

    static bool TryAcquireEntityLockInMemory(
        ActiveEntityState state,
        EntityLockRequestedEvent lockEv,
        List<OutboxMessageRecord> newOutboxMessages,
        DateTimeOffset now)
    {
        // Check out-of-order unlock tombstone (H6).
        string tombKey = FormatUnlockTombstoneKey(lockEv.ParentInstanceId, lockEv.ParentExecutionId, lockEv.CriticalSectionId);
        if (state.UnlockTombstones.Remove(tombKey))
        {
            return false;
        }

        if (string.IsNullOrEmpty(lockEv.ParentInstanceId) || lockEv.LockSet.Count == 0)
        {
            return false;
        }

        state.Lock = new EntityLockState(lockEv.CriticalSectionId, lockEv.ParentInstanceId, lockEv.ParentExecutionId);
        state.LastModifiedUtc = now;

        int nextPos = lockEv.Position + 1;
        long seq = ++state.OutboxSequence;
        DateTimeOffset ts = state.AllocateMonotonicOutboxTimestamp(now);

        if (nextPos < lockEv.LockSet.Count)
        {
            string nextEntityStr = lockEv.LockSet[nextPos];
            EntityLockRequestedEvent forwarded = new(
                EventId: -1,
                Timestamp: ts,
                CriticalSectionId: lockEv.CriticalSectionId,
                LockSet: lockEv.LockSet,
                Position: nextPos,
                ParentInstanceId: lockEv.ParentInstanceId)
            {
                ParentExecutionId = lockEv.ParentExecutionId,
            };
            newOutboxMessages.Add(new OutboxMessageRecord(
                MessageId: $"{state.SenderKey}-{seq:D10}-lockhop",
                Kind: MessageKinds.EntityLockRequest,
                TargetInstanceId: nextEntityStr,
                Event: forwarded)
            {
                SenderKey = state.SenderKey,
                SenderSequence = seq,
                SourceEpoch = state.PartitionEpoch,
            });
        }
        else
        {
            EntityLockGrantedEvent granted = new(
                EventId: -1,
                Timestamp: ts,
                CriticalSectionId: lockEv.CriticalSectionId);
            newOutboxMessages.Add(new OutboxMessageRecord(
                MessageId: $"{state.SenderKey}-{seq:D10}-lockgrant",
                Kind: MessageKinds.EntityLockGranted,
                TargetInstanceId: lockEv.ParentInstanceId,
                TargetExecutionId: lockEv.ParentExecutionId,
                Event: granted)
            {
                SenderKey = state.SenderKey,
                SenderSequence = seq,
                LockSet = lockEv.LockSet,
                SourceEpoch = state.PartitionEpoch,
            });
        }

        return true;
    }

    async Task<bool> DrainEntityBacklogChunkLockedAsync(
        WorkerRuntimeContext runtime,
        ActiveEntityState state,
        List<OutboxMessageRecord> newOutboxMessages,
        List<string> backlogBlobsToDeleteAfterCommit,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string backlogBlobName = BlobNaming.EntityBacklogBlobName(state.PartitionId, state.EntityId, state.BacklogSegment);
        BlobDownloadData? dl = await this.store
            .DownloadRangeAsync(backlogBlobName, state.BacklogConsumedOffset, MaxBacklogRangeReadBytes, cancellationToken)
            .ConfigureAwait(false);

        if (dl is null || dl.Content.IsEmpty)
        {
            state.HasBacklog = false;
            state.BacklogSegment++;
            state.BacklogConsumedOffset = 0;
            state.BacklogCount = 0;
            state.BacklogBlobETag = null;
            state.BacklogBlobLength = 0;
            if (dl is not null)
            {
                backlogBlobsToDeleteAfterCommit.Add(backlogBlobName);
            }

            return true;
        }

        state.BacklogBlobETag = dl.ETag;
        state.BacklogBlobLength = dl.ContentLength;

        List<(InboxMessagePayload Message, long EndRelativeOffset)> lines = EntityBlobSerializer
            .DeserializeBacklogLines(dl.Content, out long cleanBytes);

        if (lines.Count == 0)
        {
            long nextOffset = state.BacklogConsumedOffset + cleanBytes;
            if (nextOffset >= dl.ContentLength || cleanBytes == 0)
            {
                state.HasBacklog = false;
                state.BacklogSegment++;
                state.BacklogConsumedOffset = 0;
                state.BacklogCount = 0;
                state.BacklogBlobETag = null;
                state.BacklogBlobLength = 0;
                backlogBlobsToDeleteAfterCommit.Add(backlogBlobName);
            }
            else
            {
                state.BacklogConsumedOffset = nextOffset;
            }

            return true;
        }

        List<PendingEntityDelivery> batchOps = [];
        long advancedBytes = 0;
        int consumedItems = 0;
        EntityLockRequestedEvent? lockToAcquire = null;
        InboxMessagePayload? lockMessage = null;

        foreach ((InboxMessagePayload msg, long endRelOffset) in lines)
        {
            if (state.IsCommittedDuplicateLocked(msg))
            {
                advancedBytes = endRelOffset;
                consumedItems++;
                continue;
            }

            if (string.Equals(msg.Kind, MessageKinds.EntityLockRequest, StringComparison.Ordinal))
            {
                if (batchOps.Count > 0)
                {
                    // Stop before lock request so preceding operations run first; acquire lock right after in same commit.
                    lockToAcquire = msg.Event as EntityLockRequestedEvent;
                    lockMessage = msg;
                    advancedBytes = endRelOffset;
                    consumedItems++;
                    break;
                }

                lockToAcquire = msg.Event as EntityLockRequestedEvent;
                lockMessage = msg;
                advancedBytes = endRelOffset;
                consumedItems++;
                break;
            }

            if (string.Equals(msg.Kind, MessageKinds.EntityUnlock, StringComparison.Ordinal))
            {
                // Unlocks normally use the control lane, but handle cleanly if ever present in backlog.
                if (msg.Event is EntityUnlockSentEvent uEv)
                {
                    string tombKey = FormatUnlockTombstoneKey(uEv.ParentInstanceId, uEv.ParentExecutionId, uEv.CriticalSectionId);
                    state.UnlockTombstones[tombKey] = now;
                }

                state.RecordReceiptInMemory(msg, now);
                advancedBytes = endRelOffset;
                consumedItems++;
                continue;
            }

            batchOps.Add(new PendingEntityDelivery(msg, CommitTcs: null));
            advancedBytes = endRelOffset;
            consumedItems++;
            if (batchOps.Count >= MaxEntityBatchSize)
            {
                break;
            }
        }

        if (batchOps.Count > 0)
        {
            bool parked = await this.ExecuteEntityOperationDeliveriesAsync(
                runtime,
                state,
                batchOps,
                newOutboxMessages,
                now,
                cancellationToken).ConfigureAwait(false);
            if (parked)
            {
                // Unregistered entity type: keep backlog offset as-is so signals remain safely parked!
                return newOutboxMessages.Count > 0;
            }
        }

        if (lockToAcquire is not null && lockMessage is not null)
        {
            state.RecordReceiptInMemory(lockMessage, now);
            TryAcquireEntityLockInMemory(state, lockToAcquire, newOutboxMessages, now);
        }

        state.BacklogConsumedOffset += advancedBytes;
        state.BacklogCount = Math.Max(0, state.BacklogCount - consumedItems);

        if (state.BacklogConsumedOffset >= dl.ContentLength)
        {
            state.HasBacklog = false;
            state.BacklogSegment++;
            state.BacklogConsumedOffset = 0;
            state.BacklogCount = 0;
            state.BacklogBlobETag = null;
            state.BacklogBlobLength = 0;
            backlogBlobsToDeleteAfterCommit.Add(backlogBlobName);
        }

        return true;
    }

    /// <summary>
    /// Spills blocked non-owner messages to the entity's Append Blob backlog in 1 AppendBlock call.
    /// Enforces <see cref="AzureBlobStorageOptions.MaxEntityBacklogBytes"/> by failing excess two-way calls
    /// cleanly with <c>EntityBacklogLimitExceeded</c> while never dropping accepted one-way signals.
    /// Returns <c>true</c> if the entity snapshot itself must be committed (<c>HasBacklog</c> flipped to true).
    /// </summary>
    async Task<bool> SpillDeliveriesToBacklogLockedAsync(
        ActiveEntityState state,
        List<PendingEntityDelivery> deliveriesToSpill,
        List<PendingEntityDelivery> spilledDeliveries,
        List<OutboxMessageRecord> newOutboxMessages,
        List<PendingEntityDelivery> deliveriesToSettleOnCommit,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string backlogBlobName = BlobNaming.EntityBacklogBlobName(state.PartitionId, state.EntityId, state.BacklogSegment);

        // Ensure backlog append blob exists and we know its exact ETag and length.
        if (string.IsNullOrEmpty(state.BacklogBlobETag))
        {
            BlobPropertiesData? existing = await this.store.GetPropertiesAsync(backlogBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                state.BacklogBlobETag = existing.ETag;
                state.BacklogBlobLength = existing.ContentLength;
            }
            else
            {
                try
                {
                    BlobWriteResult created = await this.store.CreateAppendBlobAsync(
                        backlogBlobName,
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["epoch"] = state.PartitionEpoch.ToString(CultureInfo.InvariantCulture),
                        },
                        expectedETag: null,
                        ifNoneMatch: true,
                        cancellationToken,
                        contentType: NdjsonHistoryLogSerializer.DefaultContentType).ConfigureAwait(false);
                    state.BacklogBlobETag = created.ETag;
                    state.BacklogBlobLength = 0;
                }
                catch (BlobAlreadyExistsException)
                {
                    BlobPropertiesData? props = await this.store.GetPropertiesAsync(backlogBlobName, cancellationToken)
                        .ConfigureAwait(false);
                    if (props is null)
                    {
                        throw new BlobLeaseFencedException($"Backlog blob '{backlogBlobName}' vanished during creation.");
                    }

                    state.BacklogBlobETag = props.ETag;
                    state.BacklogBlobLength = props.ContentLength;
                }
            }
        }

        // Enforce MaxEntityBacklogBytes backpressure for two-way calls; always accept signals and lock requests.
        List<InboxMessagePayload> payloadsToAppend = new(deliveriesToSpill.Count);
        List<PendingEntityDelivery> acceptedSpills = new(deliveriesToSpill.Count);
        long projectedUnreadBytes = Math.Max(0, state.BacklogBlobLength - state.BacklogConsumedOffset);

        foreach (PendingEntityDelivery d in deliveriesToSpill)
        {
            int approxSize = NdjsonHistoryLogSerializer.SerializeInboxMessage(d.Message).Length + 1;
            if (projectedUnreadBytes + approxSize > this.options.MaxEntityBacklogBytes
                && string.Equals(d.Message.Kind, MessageKinds.EntityCall, StringComparison.Ordinal)
                && d.Message.Event is EntityOperationCalledEvent call
                && !string.IsNullOrEmpty(call.ParentInstanceId))
            {
                TaskFailureDetails backpressureFailure = new(
                    ErrorType: "EntityBacklogLimitExceeded",
                    ErrorMessage: $"Entity '{state.EntityId}' backlog exceeded MaxEntityBacklogBytes ({this.options.MaxEntityBacklogBytes} bytes).",
                    StackTrace: null,
                    InnerFailure: null,
                    Properties: null,
                    IsNonRetriable: false);
                newOutboxMessages.Add(CreateEntityCallResponseOutbox(
                    state,
                    call.ParentInstanceId,
                    call.ParentExecutionId,
                    call.RequestId,
                    new EntityOperationResult(FailureDetails: backpressureFailure),
                    now));
                state.RecordReceiptInMemory(d.Message, now);
                deliveriesToSettleOnCommit.Add(d);
                continue;
            }

            if (projectedUnreadBytes + approxSize > this.options.MaxEntityBacklogBytes)
            {
                this.logger.LogWarning(
                    "Entity '{EntityId}' backlog ({Bytes} bytes) exceeded MaxEntityBacklogBytes ({Limit} bytes); retaining accepted signal/lock request.",
                    state.EntityId,
                    projectedUnreadBytes + approxSize,
                    this.options.MaxEntityBacklogBytes);
            }

            payloadsToAppend.Add(d.Message);
            acceptedSpills.Add(d);
            projectedUnreadBytes += approxSize;
        }

        if (payloadsToAppend.Count == 0)
        {
            return false;
        }

        ReadOnlyMemory<byte> encodedLines = EntityBlobSerializer.SerializeBacklogLines(payloadsToAppend);
        BlobWriteResult appendResult = await this.store.AppendBytesAsync(
            backlogBlobName,
            encodedLines,
            state.BacklogBlobETag!,
            state.BacklogBlobLength,
            this.options.MaxAppendBlockSizeBytes,
            cancellationToken).ConfigureAwait(false);

        state.BacklogBlobETag = appendResult.ETag;
        state.BacklogBlobLength = appendResult.ContentLength;
        state.BacklogCount += payloadsToAppend.Count;

        bool flippedHasBacklog = !state.HasBacklog;
        if (flippedHasBacklog)
        {
            state.HasBacklog = true;
            // Must settle these only AFTER PUT entities/ records HasBacklog = true!
            deliveriesToSettleOnCommit.AddRange(acceptedSpills);
        }
        else
        {
            spilledDeliveries.AddRange(acceptedSpills);
        }

        return flippedHasBacklog;
    }

    async Task CommitEntitySnapshotLockedAsync(
        ActiveEntityState state,
        List<OutboxMessageRecord> newOutboxMessages,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Prune expired client dedupe IDs & unlock tombstones.
        TimeSpan retention = this.GetEmptyEntityRetentionHorizon();
        DateTimeOffset expiryCutoff = now - retention;
        state.PruneExpiredReceipts(expiryCutoff);

        // Piggyback removal of already-delivered outbox IDs onto this PUT (P1: 0 extra PUTs while busy!).
        HashSet<string> acksAppliedInThisCommit = new(StringComparer.Ordinal);
        foreach (string deliveredId in state.DeliveredOutboxIds.Keys)
        {
            acksAppliedInThisCommit.Add(deliveredId);
        }

        List<OutboxMessageRecord> committedOutbox = [];
        foreach (KeyValuePair<string, OutboxMessageRecord> pair in state.UndeliveredOutbox)
        {
            if (!acksAppliedInThisCommit.Contains(pair.Key))
            {
                committedOutbox.Add(pair.Value);
            }
        }

        foreach (OutboxMessageRecord msg in newOutboxMessages)
        {
            committedOutbox.Add(msg);
        }

        string commitId = Guid.NewGuid().ToString("N");
        bool needsActiveMarker = committedOutbox.Count > 0
            || (state.Lock is null && state.HasBacklog);

        // Step 1: Ensure active/ marker exists BEFORE committing entity snapshot (so recovery always finds outbox/backlog).
        if (needsActiveMarker && state.ActiveBlobETag is null)
        {
            state.ActiveBlobETag = await this.store.UploadBlockBlobAsync(
                state.ActiveBlobName,
                ReadOnlyMemory<byte>.Empty,
                metadata: null,
                ifNoneMatch: false,
                cancellationToken).ConfigureAwait(false);
        }

        EntitySnapshotPayload snapshot = new(
            SchemaVersion: 1,
            EntityId: state.EntityId.ToString(),
            State: state.SerializedState,
            LastModifiedUtc: state.LastModifiedUtc == default ? now : state.LastModifiedUtc,
            CommitId: commitId,
            Lock: state.Lock,
            OutboxSequence: state.OutboxSequence,
            LastOutboxTimestampUtc: state.LastOutboxTimestampUtc,
            HasBacklog: state.HasBacklog,
            BacklogSegment: state.BacklogSegment,
            BacklogConsumedOffset: state.BacklogConsumedOffset,
            BacklogCount: state.BacklogCount,
            Outbox: committedOutbox,
            SenderWatermarks: state.SenderWatermarks,
            ClientProcessedMsgIds: state.ClientProcessedMsgIds,
            UnlockTombstones: state.UnlockTombstones);

        ReadOnlyMemory<byte> bytes = EntityBlobSerializer.SerializeSnapshot(snapshot);
        bool cleanable = snapshot.State is null
            && snapshot.Lock is null
            && !snapshot.HasBacklog
            && snapshot.Outbox.Count == 0
            && snapshot.UnlockTombstones.Count == 0;

        Dictionary<string, string> metadata = BlobNaming.CreateEntityBlobMetadata(
            hasState: snapshot.State is not null,
            lastModifiedUtc: snapshot.LastModifiedUtc,
            backlogCount: snapshot.BacklogCount,
            cleanable: cleanable,
            epoch: state.PartitionEpoch,
            commitId: commitId,
            lockedByInstanceId: snapshot.Lock?.OwnerInstanceId,
            lockOwnerExecutionId: snapshot.Lock?.OwnerExecutionId,
            lockCriticalSectionId: snapshot.Lock?.CriticalSectionId);

        // Step 2: Atomic conditional PUT with H2 silent-retry 412/409 commitid reconciliation!
        string newETag;
        if (!state.ExistsInStorage)
        {
            try
            {
                newETag = await this.store.UploadBlockBlobAsync(
                    state.BlobName,
                    bytes,
                    metadata,
                    ifNoneMatch: true,
                    cancellationToken,
                    contentType: "application/json").ConfigureAwait(false);
            }
            catch (BlobAlreadyExistsException)
            {
                BlobPropertiesData? check = await this.store.GetPropertiesAsync(state.BlobName, cancellationToken)
                    .ConfigureAwait(false);
                if (check is not null
                    && BlobNaming.TryReadEntityMetadataSummary(state.EntityId, check.Metadata, out EntityMetadataSummary checkSummary)
                    && string.Equals(checkSummary.CommitId, commitId, StringComparison.Ordinal))
                {
                    newETag = check.ETag;
                }
                else
                {
                    throw new BlobLeaseFencedException($"Entity '{state.EntityId}' already existed during conditional create.");
                }
            }
        }
        else
        {
            try
            {
                newETag = await this.store.UploadBlockBlobAsync(
                    state.BlobName,
                    bytes,
                    metadata,
                    ifNoneMatch: false,
                    cancellationToken,
                    expectedETag: state.ETag,
                    contentType: "application/json").ConfigureAwait(false);
            }
            catch (BlobLeaseFencedException)
            {
                BlobPropertiesData? check = await this.store.GetPropertiesAsync(state.BlobName, cancellationToken)
                    .ConfigureAwait(false);
                if (check is not null
                    && BlobNaming.TryReadEntityMetadataSummary(state.EntityId, check.Metadata, out EntityMetadataSummary checkSummary)
                    && string.Equals(checkSummary.CommitId, commitId, StringComparison.Ordinal))
                {
                    newETag = check.ETag;
                }
                else
                {
                    throw;
                }
            }
        }

        // Step 3: Commit succeeded! Publish committed state, clear applied outbox acks, and register new outbox items.
        lock (state.SyncRoot)
        {
            state.ExistsInStorage = true;
            state.ETag = newETag;
            state.LastActivityUtc = now;
            state.CommittedOutboxCountOnDisk = committedOutbox.Count;

            foreach (string ackId in acksAppliedInThisCommit)
            {
                state.DeliveredOutboxIds.TryRemove(ackId, out _);
            }

            foreach (OutboxMessageRecord msg in newOutboxMessages)
            {
                state.UndeliveredOutbox[msg.MessageId] = msg;
            }
        }

        // Delete active/ marker if no longer needed (committed snapshot proves 0 outbox & no unlocked backlog).
        if (!needsActiveMarker && state.ActiveBlobETag is { } markerETag)
        {
            state.ActiveBlobETag = null;
            try
            {
                await this.store.DeleteBlobIfExistsAsync(
                    state.ActiveBlobName,
                    leaseId: null,
                    expectedETag: markerETag,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (BlobLeaseFencedException)
            {
                // Another owner adopted the marker; ignore safely.
            }
            catch (Exception ex)
            {
                this.logger.LogDebug(ex, "Transient error deleting entity active marker '{BlobName}'.", state.ActiveBlobName);
            }
        }
    }

    static OutboxMessageRecord CreateEntityCallResponseOutbox(
        ActiveEntityState state,
        string parentInstanceId,
        string? parentExecutionId,
        string requestId,
        EntityOperationResult opResult,
        DateTimeOffset now)
    {
        long seq = ++state.OutboxSequence;
        DateTimeOffset ts = state.AllocateMonotonicOutboxTimestamp(now);
        HistoryEvent responseEvent = opResult.FailureDetails is not null
            ? new EntityOperationFailedEvent(-1, ts, requestId, opResult.FailureDetails)
            : new EntityOperationCompletedEvent(-1, ts, requestId, opResult.Result);

        return new OutboxMessageRecord(
            MessageId: $"{state.SenderKey}-{seq:D10}-resp",
            Kind: MessageKinds.EntityCallResponse,
            TargetInstanceId: parentInstanceId,
            TargetExecutionId: parentExecutionId,
            Event: responseEvent)
        {
            SenderKey = state.SenderKey,
            SenderSequence = seq,
            SourceEpoch = state.PartitionEpoch,
        };
    }

    void TriggerEntityOutboxDeliveryLoop(ActiveEntityState state)
    {
        lock (state.SyncRoot)
        {
            if (state.IsFenced || state.IsOutboxLoopScheduled || state.UndeliveredOutbox.IsEmpty)
            {
                return;
            }

            state.IsOutboxLoopScheduled = true;
        }

        _ = Task.Run(() => this.DrainEntityOutboxAsync(state), CancellationToken.None);
    }

    /// <summary>
    /// Bounded, per-target-ordered, cross-target-parallel outbox dispatcher for entities (Opus P4 + GPT).
    /// </summary>
    async Task DrainEntityOutboxAsync(ActiveEntityState state)
    {
        CancellationToken stoppingToken = this.workerCts?.Token ?? this.disposeCts.Token;
        try
        {
            while (!state.IsFenced && !stoppingToken.IsCancellationRequested)
            {
                KeyValuePair<string, OutboxMessageRecord>[] snapshot = state.UndeliveredOutbox.ToArray();
                if (snapshot.Length == 0)
                {
                    lock (state.SyncRoot)
                    {
                        if (state.UndeliveredOutbox.IsEmpty)
                        {
                            state.IsOutboxLoopScheduled = false;
                            if (state.CommittedOutboxCountOnDisk > 0 || (state.ActiveBlobETag is not null && (state.Lock is not null || !state.HasBacklog)))
                            {
                                state.OutboxIdleClearDueUtc ??= this.UtcNow() + EntityOutboxIdleDebounce;
                                this.entitiesWithPendingOutboxRetry[state.EntityId] = 0;
                            }
                            else
                            {
                                this.entitiesWithPendingOutboxRetry.TryRemove(state.EntityId, out _);
                            }

                            return;
                        }
                    }

                    continue;
                }

                // Group by target instance ID so messages to distinct targets deliver in parallel while keeping strict FIFO per target!
                Dictionary<string, List<OutboxMessageRecord>> byTarget = new(StringComparer.Ordinal);
                foreach (KeyValuePair<string, OutboxMessageRecord> pair in snapshot)
                {
                    if (!byTarget.TryGetValue(pair.Value.TargetInstanceId, out List<OutboxMessageRecord>? list))
                    {
                        list = [];
                        byTarget[pair.Value.TargetInstanceId] = list;
                    }

                    list.Add(pair.Value);
                }

                int anyFailure = 0;
                List<Task> targetTasks = new(byTarget.Count);
                foreach (List<OutboxMessageRecord> targetMsgs in byTarget.Values)
                {
                    targetMsgs.Sort(CompareOutboxMessages);
                    targetTasks.Add(this.DeliverEntityOutboxForTargetAsync(state, targetMsgs, () => Interlocked.Exchange(ref anyFailure, 1), stoppingToken));
                }

                await Task.WhenAll(targetTasks).ConfigureAwait(false);

                if (Volatile.Read(ref anyFailure) != 0)
                {
                    this.entitiesWithPendingOutboxRetry[state.EntityId] = 0;
                    lock (state.SyncRoot)
                    {
                        state.IsOutboxLoopScheduled = false;
                    }

                    return;
                }
            }
        }
        finally
        {
            lock (state.SyncRoot)
            {
                state.IsOutboxLoopScheduled = false;
            }
        }
    }

    async Task DeliverEntityOutboxForTargetAsync(
        ActiveEntityState state,
        List<OutboxMessageRecord> targetMsgs,
        Action markFailure,
        CancellationToken stoppingToken)
    {
        foreach (OutboxMessageRecord msg in targetMsgs)
        {
            bool delivered = false;
            for (int attempt = 0; attempt < 3 && !stoppingToken.IsCancellationRequested && !state.IsFenced; attempt++)
            {
                await this.outboxDeliveryConcurrency.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    await this.DeliverOutboxMessageAsync(msg, stoppingToken, allowLocalFastPath: true).ConfigureAwait(false);
                    if (state.UndeliveredOutbox.TryRemove(msg.MessageId, out _))
                    {
                        state.DeliveredOutboxIds[msg.MessageId] = 0;
                    }

                    delivered = true;
                    break;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(
                        ex,
                        "Transient error delivering entity outbox message '{MessageId}' from '{EntityId}' (attempt {Attempt}/3).",
                        msg.MessageId,
                        state.EntityId,
                        attempt + 1);
                }
                finally
                {
                    this.outboxDeliveryConcurrency.Release();
                }

                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), stoppingToken).ConfigureAwait(false);
                }
            }

            if (!delivered)
            {
                // Strict FIFO per target: stop delivering later messages to this target until earlier one succeeds.
                markFailure();
                return;
            }
        }
    }

    async Task CompactDeliveredEntityOutboxIfIdleAsync(ActiveEntityState state, CancellationToken cancellationToken)
    {
        if (state.IsFenced || !state.UndeliveredOutbox.IsEmpty)
        {
            return;
        }

        if (!await state.EntityGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (state.IsFenced || !state.IsLoaded || !state.UndeliveredOutbox.IsEmpty)
            {
                return;
            }

            if (state.CommittedOutboxCountOnDisk == 0 && (state.ActiveBlobETag is null || (state.Lock is null && state.HasBacklog)))
            {
                state.OutboxIdleClearDueUtc = null;
                this.entitiesWithPendingOutboxRetry.TryRemove(state.EntityId, out _);
                return;
            }

            await this.CommitEntitySnapshotLockedAsync(state, [], this.UtcNow(), cancellationToken).ConfigureAwait(false);
            state.OutboxIdleClearDueUtc = null;
            this.entitiesWithPendingOutboxRetry.TryRemove(state.EntityId, out _);
        }
        catch (BlobLeaseFencedException)
        {
            await this.FenceEntityAsync(state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Deferred outbox compaction failed for entity '{EntityId}'; will retry.", state.EntityId);
        }
        finally
        {
            state.EntityGate.Release();
        }
    }

    internal async Task<bool> RecoverSingleEntityInPartitionAsync(
        OwnedPartitionState partition,
        EntityInstanceId entityId,
        CancellationToken cancellationToken)
    {
        if (this.activeEntities.TryGetValue(entityId, out ActiveEntityState? existing)
            && !existing.IsFenced
            && existing.PartitionEpoch == partition.Epoch
            && existing.IsLoaded)
        {
            return true;
        }

        TaskCompletionSource<bool> leaderTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> existingOrLeader = this.inFlightEntityRecoveries.GetOrAdd(entityId, leaderTcs.Task);
        if (!ReferenceEquals(existingOrLeader, leaderTcs.Task))
        {
            return await existingOrLeader.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            bool recovered = await this.RecoverSingleEntityInPartitionCoreAsync(partition, entityId, cancellationToken)
                .ConfigureAwait(false);
            leaderTcs.TrySetResult(recovered);
            return recovered;
        }
        catch (Exception ex)
        {
            leaderTcs.TrySetException(ex);
            throw;
        }
        finally
        {
            this.inFlightEntityRecoveries.TryRemove(new KeyValuePair<EntityInstanceId, Task<bool>>(entityId, leaderTcs.Task));
        }
    }

    async Task<bool> RecoverSingleEntityInPartitionCoreAsync(
        OwnedPartitionState partition,
        EntityInstanceId entityId,
        CancellationToken cancellationToken)
    {
        WorkerRuntimeContext? runtime = Volatile.Read(ref this.workerContext);
        if (runtime is null || partition.IsFenced || this.UtcNow() >= partition.LeaseExpiresAtUtc)
        {
            return false;
        }

        string entityBlobName = BlobNaming.EntityBlobName(entityId);
        string activeBlobName = BlobNaming.EntityActiveBlobName(partition.PartitionId, entityId);

        BlobDownloadData? download;
        string fencedETag;
        EntitySnapshotPayload snapshot;

        while (true)
        {
            download = await this.store
                .DownloadAsync(entityBlobName, this.options.MaxEntityBlobSizeBytes, cancellationToken)
                .ConfigureAwait(false);

            if (download is null)
            {
                // Orphan marker (crashed after active/ PUT, before first entity PUT): safe to delete.
                await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: null, cancellationToken)
                    .ConfigureAwait(false);
                return false;
            }

            long existingEpoch = BlobNaming.ReadEpoch(download.Metadata);
            if (existingEpoch > partition.Epoch)
            {
                this.logger.LogWarning(
                    "Detected higher epoch ({ExistingEpoch} > {LocalEpoch}) on entity '{EntityId}'; fencing stale partition {PartitionId}.",
                    existingEpoch,
                    partition.Epoch,
                    entityId,
                    partition.PartitionId);
                await this.ReleaseOwnedPartitionAsync(partition.PartitionId, releaseLeaseInStorage: false)
                    .ConfigureAwait(false);
                return false;
            }

            snapshot = EntityBlobSerializer.DeserializeSnapshot(download.Content);
            bool cleanable = snapshot.State is null
                && snapshot.Lock is null
                && !snapshot.HasBacklog
                && snapshot.Outbox.Count == 0
                && snapshot.UnlockTombstones.Count == 0;

            // H3(c): Preserve ALL summary metadata fields when bumping epoch!
            Dictionary<string, string> epochMetadata = BlobNaming.CreateEntityBlobMetadata(
                hasState: snapshot.State is not null,
                lastModifiedUtc: snapshot.LastModifiedUtc,
                backlogCount: snapshot.BacklogCount,
                cleanable: cleanable,
                epoch: partition.Epoch,
                commitId: snapshot.CommitId,
                lockedByInstanceId: snapshot.Lock?.OwnerInstanceId,
                lockOwnerExecutionId: snapshot.Lock?.OwnerExecutionId,
                lockCriticalSectionId: snapshot.Lock?.CriticalSectionId);

            try
            {
                fencedETag = await this.store.SetMetadataAsync(
                    entityBlobName,
                    epochMetadata,
                    leaseId: null,
                    expectedETag: download.ETag,
                    cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (BlobLeaseFencedException)
            {
                if (partition.IsFenced)
                {
                    return false;
                }
            }
        }

        // H3(a): Adopt the active marker by re-PUTting it to bump its ETag so any zombie owner's delayed DELETE gets 412!
        string adoptedMarkerETag = await this.store.UploadBlockBlobAsync(
            activeBlobName,
            ReadOnlyMemory<byte>.Empty,
            metadata: null,
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);

        ActiveEntityState state = new(
            partition.PartitionId,
            partition.Epoch,
            entityId,
            entityBlobName,
            activeBlobName,
            this.UtcNow());
        state.ApplyLoadedSnapshot(snapshot, fencedETag, this.UtcNow());
        state.ActiveBlobETag = adoptedMarkerETag;

        // Replay all persisted outbox messages idempotently via inbox (never local fast-path before partition is ready).
        if (snapshot.Outbox.Count > 0)
        {
            foreach (OutboxMessageRecord msg in snapshot.Outbox)
            {
                await this.DeliverOutboxMessageAsync(msg, cancellationToken, allowLocalFastPath: false)
                    .ConfigureAwait(false);
                state.DeliveredOutboxIds[msg.MessageId] = 0;
            }

            await this.CommitEntitySnapshotLockedAsync(state, [], this.UtcNow(), cancellationToken)
                .ConfigureAwait(false);
        }
        else if (snapshot.Lock is not null || !snapshot.HasBacklog)
        {
            state.ActiveBlobETag = null;
            await this.store.DeleteBlobIfExistsAsync(
                activeBlobName,
                leaseId: null,
                expectedETag: adoptedMarkerETag,
                cancellationToken).ConfigureAwait(false);
        }

        this.activeEntities[entityId] = state;

        if (partition.IsFenced)
        {
            await this.FenceEntityAsync(state).ConfigureAwait(false);
            return false;
        }

        if (state.Lock is null && state.HasBacklog)
        {
            this.TriggerEntityTurnLoop(state);
        }

        return true;
    }

    Task FenceEntityAsync(ActiveEntityState state)
    {
        state.MarkFenced();
        this.activeEntities.TryRemove(new KeyValuePair<EntityInstanceId, ActiveEntityState>(state.EntityId, state));
        this.entitiesWithPendingOutboxRetry.TryRemove(state.EntityId, out _);
        return Task.CompletedTask;
    }

    static async Task StopLocalEntityAsync(ActiveEntityState state)
    {
        bool gateAcquired = false;
        try
        {
            gateAcquired = await state.EntityGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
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
            if (gateAcquired)
            {
                try
                {
                    state.EntityGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    void WakeEntityTimerPoller()
    {
        if (this.entityTimerWakeSignal.CurrentCount == 0)
        {
            try
            {
                this.entityTimerWakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    async Task RunEntityTimerPollLoopAsync(CancellationToken stoppingToken)
    {
        TimeSpan idleDelay = this.options.MaxInboxPollingInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            bool firedAny = false;
            TimeSpan? nextDueDelay = null;
            try
            {
                if (!this.ownedPartitions.IsEmpty)
                {
                    (firedAny, nextDueDelay) = await this.DrainDueEntityTimersOnceAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "Error polling entity scheduled timers on worker '{WorkerId}'.", this.workerId);
            }

            if (firedAny)
            {
                continue;
            }

            TimeSpan waitDelay = idleDelay;
            if (nextDueDelay is { } soon && soon < waitDelay)
            {
                waitDelay = soon < TimeSpan.FromMilliseconds(20) ? TimeSpan.FromMilliseconds(20) : soon;
            }

            try
            {
                await this.entityTimerWakeSignal.WaitAsync(waitDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    const int MaxEntityTimersPerPoll = 256;

    /// <summary>
    /// Issues one worker-level <c>ListBlobsPage("timers/")</c> call (falling back to per-partition listing only
    /// if the global page truncates) and delivers due scheduled signals to their target entities before deleting
    /// the timer blobs.
    /// </summary>
    internal async Task<(bool FiredAny, TimeSpan? NextDueDelay)> DrainDueEntityTimersOnceAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = this.UtcNow();
        long nowTicks = now.UtcTicks;
        bool firedAny = false;
        TimeSpan? earliestFutureDelay = null;

        int[] ownedIds = [.. this.ownedPartitions.Keys.Order()];
        if (ownedIds.Length == 0)
        {
            return (false, null);
        }

        // Single O(1) worker-level ListBlobs("timers/") call on normal/idle polls (zero per-partition scaling cost).
        BlobListPageData globalPage = await this.store
            .ListBlobsPageAsync(
                BlobNaming.EntityTimersPrefix,
                includeMetadata: false,
                continuationToken: null,
                pageSizeHint: MaxEntityTimersPerPoll,
                cancellationToken)
            .ConfigureAwait(false);

        Dictionary<int, List<string>> dueByPartition = [];
        HashSet<int> partitionsReachedFuture = [];
        HashSet<int> partitionsSeenInGlobal = [];

        void ProcessTimerItem(string blobName, int partId, long dueTicks)
        {
            if (partitionsReachedFuture.Contains(partId))
            {
                return;
            }

            if (dueTicks <= nowTicks)
            {
                if (!dueByPartition.TryGetValue(partId, out List<string>? list))
                {
                    list = [];
                    dueByPartition[partId] = list;
                }

                list.Add(blobName);
            }
            else
            {
                // Within each timers/pNNN/ prefix, blobs are sorted chronologically by dueTicks.
                partitionsReachedFuture.Add(partId);
                TimeSpan remaining = TimeSpan.FromTicks(dueTicks - nowTicks);
                if (earliestFutureDelay is null || remaining < earliestFutureDelay.Value)
                {
                    earliestFutureDelay = remaining;
                }
            }
        }

        foreach (BlobListItemData item in globalPage.Items)
        {
            if (BlobNaming.TryParseEntityTimerBlobPath(item.Name, out int partId, out long dueTicks)
                && this.TryGetOwnedReadyPartition(partId, out _))
            {
                partitionsSeenInGlobal.Add(partId);
                ProcessTimerItem(item.Name, partId, dueTicks);
            }
        }

        // Anti-starvation fallback: only when the global 256-blob page truncated, check any owned partitions
        // that did not appear in the global page (e.g., if a lower-numbered unowned partition has >256 future timers).
        if (!string.IsNullOrEmpty(globalPage.ContinuationToken))
        {
            foreach (int ownedPartId in ownedIds)
            {
                if (cancellationToken.IsCancellationRequested
                    || partitionsSeenInGlobal.Contains(ownedPartId)
                    || !this.TryGetOwnedReadyPartition(ownedPartId, out _))
                {
                    continue;
                }

                BlobListPageData partPage = await this.store
                    .ListBlobsPageAsync(
                        BlobNaming.PartitionTimersPrefix(ownedPartId),
                        includeMetadata: false,
                        continuationToken: null,
                        pageSizeHint: 64,
                        cancellationToken)
                    .ConfigureAwait(false);

                foreach (BlobListItemData item in partPage.Items)
                {
                    if (BlobNaming.TryParseEntityTimerBlobDueTicks(item.Name, ownedPartId, out long dueTicks))
                    {
                        ProcessTimerItem(item.Name, ownedPartId, dueTicks);
                        if (partitionsReachedFuture.Contains(ownedPartId))
                        {
                            break;
                        }
                    }
                }
            }
        }

        foreach (KeyValuePair<int, List<string>> partEntry in dueByPartition)
        {
            int partId = partEntry.Key;
            List<string> dueBlobNames = partEntry.Value;
            if (dueBlobNames.Count == 0
                || cancellationToken.IsCancellationRequested
                || !this.TryGetOwnedReadyPartition(partId, out _))
            {
                continue;
            }

            Dictionary<EntityInstanceId, List<(string BlobName, string ETag, InboxMessagePayload Message)>> byEntity = new();
            foreach (string blobName in dueBlobNames)
            {
                BlobDownloadData? dl = await this.store
                    .DownloadAsync(blobName, this.options.MaxEntityBlobSizeBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (dl is null)
                {
                    continue;
                }

                InboxMessagePayload? payload;
                try
                {
                    payload = NdjsonHistoryLogSerializer.DeserializeInboxMessage(dl.Content);
                }
                catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
                {
                    this.logger.LogError(ex, "Deleting malformed scheduled entity timer blob '{BlobName}'.", blobName);
                    await this.store.DeleteBlobIfExistsAsync(blobName, leaseId: null, expectedETag: dl.ETag, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (payload is null)
                {
                    await this.store.DeleteBlobIfExistsAsync(blobName, leaseId: null, expectedETag: dl.ETag, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                EntityInstanceId targetId = EntityInstanceId.FromString(payload.TargetInstanceId);
                if (!byEntity.TryGetValue(targetId, out var list))
                {
                    list = [];
                    byEntity[targetId] = list;
                }

                list.Add((blobName, dl.ETag, payload));
            }

            foreach (var pair in byEntity)
            {
                if (!this.TryGetOwnedReadyPartition(partId, out OwnedPartitionState partition))
                {
                    break;
                }

                try
                {
                    List<InboxMessagePayload> msgs = pair.Value.Select(x => x.Message).ToList();
                    await this.DeliverEntityBatchToOwnedPartitionAsync(partition, pair.Key, msgs, cancellationToken)
                        .ConfigureAwait(false);

                    await Task.WhenAll(pair.Value.Select(x =>
                        this.store.DeleteBlobIfExistsAsync(x.BlobName, leaseId: null, expectedETag: x.ETag, cancellationToken)))
                        .ConfigureAwait(false);
                    firedAny = true;
                }
                catch (BlobLeaseFencedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Error firing scheduled signal(s) for entity '{EntityId}'; will retry.", pair.Key);
                }
            }
        }

        return (firedAny, earliestFutureDelay);
    }

    void TrackLocalUploadedInboxBlob(string targetInstanceId, string blobName)
    {
        ConcurrentDictionary<string, byte> set = this.localUploadedInboxBlobsByTarget
            .GetOrAdd(targetInstanceId, static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        set[blobName] = 0;
        this.localUploadedInboxBlobTargets[blobName] = targetInstanceId;
    }

    void UntrackLocalUploadedInboxBlob(string blobName)
    {
        if (this.localUploadedInboxBlobTargets.TryRemove(blobName, out string? targetId)
            && this.localUploadedInboxBlobsByTarget.TryGetValue(targetId, out ConcurrentDictionary<string, byte>? set))
        {
            set.TryRemove(blobName, out _);
            if (set.IsEmpty)
            {
                this.localUploadedInboxBlobsByTarget.TryRemove(targetId, out _);
            }
        }
    }

    void ClearMissingLocalUploadedInboxBlobs(HashSet<string> currentlyListedNames)
    {
        if (this.localUploadedInboxBlobTargets.IsEmpty)
        {
            return;
        }

        foreach (KeyValuePair<string, string> pair in this.localUploadedInboxBlobTargets)
        {
            int partId = BlobNaming.GetPartitionId(pair.Value, this.options.PartitionCount);
            if (this.TryGetOwnedReadyPartition(partId, out _) && !currentlyListedNames.Contains(pair.Key))
            {
                this.UntrackLocalUploadedInboxBlob(pair.Key);
            }
        }
    }

    bool HasPendingLocalInboxUploads(string targetInstanceId)
    {
        return this.localUploadedInboxBlobsByTarget.TryGetValue(targetInstanceId, out ConcurrentDictionary<string, byte>? set)
            && !set.IsEmpty;
    }

    static (string? OwnerInstanceId, string? OwnerExecutionId) ExtractSenderOrchestration(InboxMessagePayload msg)
    {
        return msg.Event switch
        {
            EntityOperationCalledEvent c => (c.ParentInstanceId, c.ParentExecutionId),
            EntityLockRequestedEvent l => (l.ParentInstanceId, l.ParentExecutionId),
            EntityUnlockSentEvent u => (u.ParentInstanceId, u.ParentExecutionId),
            _ => (null, null),
        };
    }

    static string FormatUnlockTombstoneKey(string? ownerInstanceId, string? ownerExecutionId, string criticalSectionId)
        => $"{ownerInstanceId ?? string.Empty}|{ownerExecutionId ?? string.Empty}|{criticalSectionId}";

    static void CompleteEntityDeliveries(ActiveEntityState state, List<PendingEntityDelivery> deliveries)
    {
        if (deliveries.Count == 0)
        {
            return;
        }

        lock (state.SyncRoot)
        {
            foreach (PendingEntityDelivery d in deliveries)
            {
                if (!string.IsNullOrEmpty(d.Message.MessageId))
                {
                    state.InFlightMessageWaiters.Remove(d.Message.MessageId);
                }
            }
        }

        foreach (PendingEntityDelivery d in deliveries)
        {
            d.CommitTcs?.TrySetResult();
        }
    }

    static void FailEntityDeliveries(ActiveEntityState state, List<PendingEntityDelivery> deliveries, Exception ex)
    {
        if (deliveries.Count == 0)
        {
            return;
        }

        lock (state.SyncRoot)
        {
            foreach (PendingEntityDelivery d in deliveries)
            {
                if (!string.IsNullOrEmpty(d.Message.MessageId))
                {
                    state.InFlightMessageWaiters.Remove(d.Message.MessageId);
                }
            }
        }

        foreach (PendingEntityDelivery d in deliveries)
        {
            d.CommitTcs?.TrySetException(ex);
        }
    }

    internal sealed record PendingEntityDelivery(
        InboxMessagePayload Message,
        TaskCompletionSource? CommitTcs);

    internal sealed class ActiveEntityState
    {
        int fenced;

        public ActiveEntityState(
            int partitionId,
            long partitionEpoch,
            EntityInstanceId entityId,
            string blobName,
            string activeBlobName,
            DateTimeOffset now)
        {
            this.PartitionId = partitionId;
            this.PartitionEpoch = partitionEpoch;
            this.EntityId = entityId;
            this.SenderKey = $"ent:{entityId}";
            this.BlobName = blobName;
            this.ActiveBlobName = activeBlobName;
            this.LastActivityUtc = now;
        }

        public object SyncRoot { get; } = new();

        public SemaphoreSlim EntityGate { get; } = new(1, 1);

        public int PartitionId { get; }

        public long PartitionEpoch { get; }

        public EntityInstanceId EntityId { get; }

        public string SenderKey { get; }

        public string BlobName { get; }

        public string ActiveBlobName { get; }

        public bool IsLoaded { get; set; }

        public bool ExistsInStorage { get; set; }

        public string? ETag { get; set; }

        public string? ActiveBlobETag { get; set; }

        public string? SerializedState { get; set; }

        public DateTimeOffset LastModifiedUtc { get; set; }

        public DateTimeOffset LastActivityUtc { get; set; }

        public EntityLockState? Lock { get; set; }

        public long OutboxSequence { get; set; }

        public DateTimeOffset LastOutboxTimestampUtc { get; set; }

        public bool HasBacklog { get; set; }

        public int BacklogSegment { get; set; }

        public long BacklogConsumedOffset { get; set; }

        public int BacklogCount { get; set; }

        public string? BacklogBlobETag { get; set; }

        public long BacklogBlobLength { get; set; }

        public int CommittedOutboxCountOnDisk { get; set; }

        public bool IsUnregisteredTypeParked { get; set; }

        public DateTimeOffset? OutboxIdleClearDueUtc { get; set; }

        public Dictionary<string, SenderWatermark> SenderWatermarks { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, DateTimeOffset> ClientProcessedMsgIds { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, DateTimeOffset> UnlockTombstones { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, OutboxMessageRecord> UndeliveredOutbox { get; } = new(StringComparer.Ordinal);

        public ConcurrentDictionary<string, byte> DeliveredOutboxIds { get; } = new(StringComparer.Ordinal);

        public Queue<PendingEntityDelivery> ControlInbox { get; } = new();

        public Queue<PendingEntityDelivery> DataInbox { get; } = new();

        public Dictionary<string, TaskCompletionSource> InFlightMessageWaiters { get; } = new(StringComparer.Ordinal);

        public bool IsTurnLoopScheduled { get; set; }

        public bool IsOutboxLoopScheduled { get; set; }

        public bool IsFenced => Volatile.Read(ref this.fenced) != 0;

        public DateTimeOffset AllocateMonotonicOutboxTimestamp(DateTimeOffset now)
        {
            DateTimeOffset next = now > this.LastOutboxTimestampUtc
                ? now
                : this.LastOutboxTimestampUtc.AddTicks(1);
            this.LastOutboxTimestampUtc = next;
            return next;
        }

        public void ApplyLoadedSnapshot(EntitySnapshotPayload snapshot, string etag, DateTimeOffset now)
        {
            this.ExistsInStorage = true;
            this.ETag = etag;
            this.SerializedState = snapshot.State;
            this.LastModifiedUtc = snapshot.LastModifiedUtc;
            this.LastActivityUtc = now;
            this.Lock = snapshot.Lock;
            this.OutboxSequence = snapshot.OutboxSequence;
            this.LastOutboxTimestampUtc = snapshot.LastOutboxTimestampUtc;
            this.HasBacklog = snapshot.HasBacklog;
            this.BacklogSegment = snapshot.BacklogSegment;
            this.BacklogConsumedOffset = snapshot.BacklogConsumedOffset;
            this.BacklogCount = snapshot.BacklogCount;
            this.CommittedOutboxCountOnDisk = snapshot.Outbox.Count;

            this.SenderWatermarks.Clear();
            foreach (KeyValuePair<string, SenderWatermark> pair in snapshot.SenderWatermarks)
            {
                this.SenderWatermarks[pair.Key] = pair.Value;
            }

            this.ClientProcessedMsgIds.Clear();
            foreach (KeyValuePair<string, DateTimeOffset> pair in snapshot.ClientProcessedMsgIds)
            {
                this.ClientProcessedMsgIds[pair.Key] = pair.Value;
            }

            this.UnlockTombstones.Clear();
            foreach (KeyValuePair<string, DateTimeOffset> pair in snapshot.UnlockTombstones)
            {
                this.UnlockTombstones[pair.Key] = pair.Value;
            }

            this.IsLoaded = true;
        }

        public bool IsCommittedDuplicateLocked(InboxMessagePayload msg)
        {
            if (!string.IsNullOrEmpty(msg.SenderKey) && msg.SenderSequence > 0)
            {
                return this.SenderWatermarks.TryGetValue(msg.SenderKey, out SenderWatermark? wm)
                    && msg.SenderSequence <= wm.LastSequence;
            }

            return !string.IsNullOrEmpty(msg.MessageId)
                && this.ClientProcessedMsgIds.ContainsKey(msg.MessageId);
        }

        public void RecordReceiptInMemory(InboxMessagePayload msg, DateTimeOffset now)
        {
            if (!string.IsNullOrEmpty(msg.SenderKey) && msg.SenderSequence > 0)
            {
                if (!this.SenderWatermarks.TryGetValue(msg.SenderKey, out SenderWatermark? existing)
                    || msg.SenderSequence > existing.LastSequence)
                {
                    this.SenderWatermarks[msg.SenderKey] = new SenderWatermark(msg.SenderSequence, now);
                }
            }
            else if (!string.IsNullOrEmpty(msg.MessageId))
            {
                this.ClientProcessedMsgIds[msg.MessageId] = now;
            }
        }

        public void PruneExpiredReceipts(DateTimeOffset expiryCutoff)
        {
            if (this.ClientProcessedMsgIds.Count > 0)
            {
                List<string>? toRemove = null;
                foreach (KeyValuePair<string, DateTimeOffset> pair in this.ClientProcessedMsgIds)
                {
                    if (pair.Value < expiryCutoff)
                    {
                        toRemove ??= [];
                        toRemove.Add(pair.Key);
                    }
                }

                if (toRemove is not null)
                {
                    foreach (string key in toRemove)
                    {
                        this.ClientProcessedMsgIds.Remove(key);
                    }
                }

                if (this.ClientProcessedMsgIds.Count > MaxClientProcessedMsgIds)
                {
                    foreach (string key in this.ClientProcessedMsgIds
                        .OrderBy(static p => p.Value)
                        .Take(this.ClientProcessedMsgIds.Count - MaxClientProcessedMsgIds)
                        .Select(static p => p.Key)
                        .ToList())
                    {
                        this.ClientProcessedMsgIds.Remove(key);
                    }
                }
            }

            if (this.UnlockTombstones.Count > 0)
            {
                List<string>? expiredTombs = null;
                foreach (KeyValuePair<string, DateTimeOffset> pair in this.UnlockTombstones)
                {
                    if (pair.Value < expiryCutoff)
                    {
                        expiredTombs ??= [];
                        expiredTombs.Add(pair.Key);
                    }
                }

                if (expiredTombs is not null)
                {
                    foreach (string key in expiredTombs)
                    {
                        this.UnlockTombstones.Remove(key);
                    }
                }
            }
        }

        public void MarkFenced()
        {
            if (Interlocked.Exchange(ref this.fenced, 1) == 0)
            {
                List<TaskCompletionSource> waiters = [];
                lock (this.SyncRoot)
                {
                    while (this.ControlInbox.Count > 0)
                    {
                        PendingEntityDelivery d = this.ControlInbox.Dequeue();
                        if (d.CommitTcs is not null)
                        {
                            waiters.Add(d.CommitTcs);
                        }
                    }

                    while (this.DataInbox.Count > 0)
                    {
                        PendingEntityDelivery d = this.DataInbox.Dequeue();
                        if (d.CommitTcs is not null)
                        {
                            waiters.Add(d.CommitTcs);
                        }
                    }

                    foreach (TaskCompletionSource tcs in this.InFlightMessageWaiters.Values)
                    {
                        waiters.Add(tcs);
                    }

                    this.InFlightMessageWaiters.Clear();
                }

                BlobLeaseFencedException ex = new($"Entity '{this.EntityId}' was fenced.");
                foreach (TaskCompletionSource w in waiters)
                {
                    w.TrySetException(ex);
                }
            }
        }
    }
}
