// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    const string FireAndForgetTag = "orchestration:fire-and-forget";

    async Task RecoverPartitionInstancesAsync(OwnedPartitionState partition, CancellationToken cancellationToken)
    {
        string partitionActivePrefix = BlobNaming.PartitionActivePrefix(partition.PartitionId);
        // Group per-execution markers by instanceId so multiple generations for one instance are reconciled together,
        // and collect '@'-prefixed entity recovery markers from the SAME single ListBlobs scan!
        Dictionary<string, List<(string BlobName, string ExecutionId)>> markersByInstance = new(StringComparer.Ordinal);
        HashSet<EntityInstanceId> entityMarkers = [];

        await foreach (BlobListItemData item in this.store
            .ListBlobsAsync(partitionActivePrefix, includeMetadata: false, cancellationToken)
            .ConfigureAwait(false))
        {
            if (BlobNaming.TryParseEntityActiveMarkerPath(item.Name, partition.PartitionId, out EntityInstanceId entityId))
            {
                entityMarkers.Add(entityId);
                continue;
            }

            if (BlobNaming.TryParseActiveMarkerPath(item.Name, partition.PartitionId, out string instanceId, out string execId))
            {
                if (!markersByInstance.TryGetValue(instanceId, out var list))
                {
                    list = [];
                    markersByInstance[instanceId] = list;
                }

                list.Add((item.Name, execId));
            }
        }

        if (markersByInstance.Count == 0 && entityMarkers.Count == 0)
        {
            return;
        }

        this.logger.LogInformation(
            "Found {InstanceCount} active orchestration(s) and {EntityCount} active entity marker(s) in partition {PartitionId} (epoch {Epoch}) of container '{Container}'.",
            markersByInstance.Count,
            entityMarkers.Count,
            partition.PartitionId,
            partition.Epoch,
            this.options.ContainerName);

        foreach (KeyValuePair<string, List<(string BlobName, string ExecutionId)>> pair in markersByInstance)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (partition.IsFenced)
            {
                return;
            }

            try
            {
                await this.RecoverSingleInstanceInPartitionAsync(partition, pair.Key, pair.Value, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                this.logger.LogError(
                    ex,
                    "Error recovering orchestration instance '{InstanceId}' in partition {PartitionId}. Scheduling retry.",
                    pair.Key,
                    partition.PartitionId);
                this.ScheduleRecoveryRetry(pair.Key, isErrorFailure: true);
            }
        }

        if (entityMarkers.Count > 0 && !partition.IsFenced)
        {
            await Parallel.ForEachAsync(
                entityMarkers,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(16, entityMarkers.Count),
                    CancellationToken = cancellationToken,
                },
                async (entityId, ct) =>
                {
                    if (partition.IsFenced)
                    {
                        return;
                    }

                    try
                    {
                        await this.RecoverSingleEntityInPartitionAsync(partition, entityId, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(
                            ex,
                            "Error recovering entity '{EntityId}' in partition {PartitionId}. Scheduling retry.",
                            entityId,
                            partition.PartitionId);
                        this.ScheduleEntityRecoveryRetry(entityId, isErrorFailure: true);
                    }
                }).ConfigureAwait(false);
        }
    }

    void ScheduleEntityRecoveryRetry(EntityInstanceId entityId, bool isErrorFailure)
    {
        DateTimeOffset now = this.UtcNow();
        this.pendingEntityRecoveryRetries.AddOrUpdate(
            entityId,
            _ => isErrorFailure
                ? new RecoveryRetryEntry(1, now + this.options.RecoveryRetryInterval)
                : new RecoveryRetryEntry(0, now + this.options.RecoveryRetryInterval),
            (_, existing) =>
            {
                if (!isErrorFailure)
                {
                    return new RecoveryRetryEntry(0, now + this.options.RecoveryRetryInterval);
                }

                int nextFailures = existing.ConsecutiveErrors + 1;
                double multiplier = Math.Pow(2, Math.Min(nextFailures - 1, 5));
                TimeSpan delay = TimeSpan.FromTicks((long)(this.options.RecoveryRetryInterval.Ticks * multiplier));
                return new RecoveryRetryEntry(nextFailures, now + delay);
            });
    }

    const int MaxPermanentRecoveryErrors = 5;

    async Task RunRecoveryRetryLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(this.options.RecoveryRetryInterval, this.options.TimeProvider, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // O(failing/pending): retry only instances/entities tracked in pending outbox sets instead of copying all cached entries!
            DateTimeOffset loopNow = this.UtcNow();
            foreach (string instanceId in this.instancesWithPendingOutboxRetry.Keys)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                if (!this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? activeState) || activeState.IsFenced)
                {
                    this.instancesWithPendingOutboxRetry.TryRemove(instanceId, out _);
                    continue;
                }

                if (!activeState.UndeliveredOutbox.IsEmpty)
                {
                    this.TriggerOutboxDeliveryLoop(activeState);
                }
                else if (activeState.OutboxAckPendingSinceUtc is { } pendingSince
                    && loopNow - pendingSince >= EntityOutboxIdleDebounce)
                {
                    // C1(b): Flush idle entity-targeted outbox acknowledgements so long-sleeping orchestrations do not replay stale signals.
                    _ = this.FlushIdleOrchestrationOutboxAcksAsync(activeState, stoppingToken);
                }
                else if (activeState.OutboxAckPendingSinceUtc is null)
                {
                    this.instancesWithPendingOutboxRetry.TryRemove(instanceId, out _);
                }
            }

            foreach (EntityInstanceId entityId in this.entitiesWithPendingOutboxRetry.Keys)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                if (!this.activeEntities.TryGetValue(entityId, out ActiveEntityState? entityState) || entityState.IsFenced)
                {
                    this.entitiesWithPendingOutboxRetry.TryRemove(entityId, out _);
                    continue;
                }

                if (!entityState.UndeliveredOutbox.IsEmpty)
                {
                    this.TriggerEntityOutboxDeliveryLoop(entityState);
                }
                else if (entityState.OutboxIdleClearDueUtc is { } clearDue && loopNow >= clearDue)
                {
                    _ = this.CompactDeliveredEntityOutboxIfIdleAsync(entityState, stoppingToken);
                }
                else if (entityState.OutboxIdleClearDueUtc is null)
                {
                    this.entitiesWithPendingOutboxRetry.TryRemove(entityId, out _);
                }
            }

            if (!this.pendingEntityRecoveryRetries.IsEmpty)
            {
                foreach (KeyValuePair<EntityInstanceId, RecoveryRetryEntry> pair in this.pendingEntityRecoveryRetries.ToArray())
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }

                    if (pair.Value.NextAttemptAt > loopNow)
                    {
                        continue;
                    }

                    int entityPartId = BlobNaming.GetPartitionId(pair.Key.ToString(), this.options.PartitionCount);
                    if (!this.TryGetOwnedReadyPartition(entityPartId, out OwnedPartitionState entityPart))
                    {
                        this.pendingEntityRecoveryRetries.TryRemove(pair.Key, out _);
                        continue;
                    }

                    try
                    {
                        await this.RecoverSingleEntityInPartitionAsync(entityPart, pair.Key, stoppingToken)
                            .ConfigureAwait(false);
                        this.pendingEntityRecoveryRetries.TryRemove(pair.Key, out _);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        bool isPermanentFormatError = ex is InvalidDataException or System.Text.Json.JsonException;
                        if (isPermanentFormatError && pair.Value.ConsecutiveErrors + 1 >= MaxPermanentRecoveryErrors)
                        {
                            this.pendingEntityRecoveryRetries.TryRemove(pair.Key, out _);
                            this.logger.LogError(
                                ex,
                                "Stopping recovery retries for corrupt entity '{EntityId}' after {Count} consecutive format errors.",
                                pair.Key,
                                MaxPermanentRecoveryErrors);
                        }
                        else
                        {
                            this.ScheduleEntityRecoveryRetry(pair.Key, isErrorFailure: true);
                        }
                    }
                }
            }

            if (this.pendingRecoveryRetries.IsEmpty)
            {
                continue;
            }

            DateTimeOffset now = this.UtcNow();
            foreach (KeyValuePair<string, RecoveryRetryEntry> pair in this.pendingRecoveryRetries.ToArray())
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                string instanceId = pair.Key;
                RecoveryRetryEntry entry = pair.Value;
                if (entry.NextAttemptAt > now)
                {
                    continue;
                }

                int partId = BlobNaming.GetPartitionId(instanceId, this.options.PartitionCount);
                if (!this.TryGetOwnedReadyPartition(partId, out OwnedPartitionState partition))
                {
                    this.pendingRecoveryRetries.TryRemove(instanceId, out _);
                    continue;
                }

                try
                {
                    await this.RecoverSingleInstanceInPartitionAsync(partition, instanceId, knownMarkers: null, stoppingToken)
                        .ConfigureAwait(false);
                    this.pendingRecoveryRetries.TryRemove(instanceId, out _);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // R13: Stop retrying only on permanent data-corruption errors; transient storage outages
                    // retry indefinitely with capped exponential backoff so healthy workflows are never abandoned.
                    bool isPermanentFormatError = ex is InvalidDataException or System.Text.Json.JsonException;
                    if (isPermanentFormatError && entry.ConsecutiveErrors + 1 >= MaxPermanentRecoveryErrors)
                    {
                        this.pendingRecoveryRetries.TryRemove(instanceId, out _);
                        this.logger.LogError(
                            ex,
                            "Stopping recovery retries for corrupt orchestration instance '{InstanceId}' after {Count} consecutive format errors.",
                            instanceId,
                            MaxPermanentRecoveryErrors);
                    }
                    else
                    {
                        this.ScheduleRecoveryRetry(instanceId, isErrorFailure: true);
                        this.logger.LogWarning(
                            ex,
                            "Retry recovery failed for orchestration instance '{InstanceId}' (attempt {Attempt}); backing off.",
                            instanceId,
                            entry.ConsecutiveErrors + 1);
                    }
                }
            }
        }
    }

    internal Task<bool> RecoverSingleInstanceInPartitionAsync(
        OwnedPartitionState partition,
        string instanceId,
        CancellationToken cancellationToken)
        => this.RecoverSingleInstanceInPartitionAsync(partition, instanceId, knownMarkers: null, cancellationToken);

    /// <summary>
    /// Recovers a single orchestration instance inside an owned partition, single-flighted per instance ID (T04),
    /// checking monotonic epoch ordering (R05), bumping the blob's ETag to fence any stale zombie owner, healing
    /// truncated multi-chunk tails, re-delivering unacknowledged outbox messages idempotently (T01), and re-arming
    /// activities/timers.
    /// </summary>
    internal async Task<bool> RecoverSingleInstanceInPartitionAsync(
        OwnedPartitionState partition,
        string instanceId,
        IReadOnlyList<(string BlobName, string ExecutionId)>? knownMarkers,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.ContainsKey(instanceId))
        {
            return true;
        }

        // T04: Single-flight concurrent recovery per instance ID so two callers never double-bump ETags or spawn shadow states.
        TaskCompletionSource<bool> leaderTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> existingOrLeader = this.inFlightRecoveries.GetOrAdd(instanceId, leaderTcs.Task);
        if (!ReferenceEquals(existingOrLeader, leaderTcs.Task))
        {
            return await existingOrLeader.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            bool recovered = await this.RecoverSingleInstanceInPartitionCoreAsync(
                partition,
                instanceId,
                knownMarkers,
                cancellationToken).ConfigureAwait(false);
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
            this.inFlightRecoveries.TryRemove(new KeyValuePair<string, Task<bool>>(instanceId, leaderTcs.Task));
        }
    }

    async Task<bool> RecoverSingleInstanceInPartitionCoreAsync(
        OwnedPartitionState partition,
        string instanceId,
        IReadOnlyList<(string BlobName, string ExecutionId)>? knownMarkers,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.ContainsKey(instanceId))
        {
            return true;
        }

        WorkerRuntimeContext? runtime = Volatile.Read(ref this.workerContext);
        if (runtime is null || partition.IsFenced || this.UtcNow() >= partition.LeaseExpiresAtUtc)
        {
            return false;
        }

        string instanceBlobName = this.GetInstanceBlobName(instanceId);

        // Discover active markers for this instance if caller did not pass them.
        List<(string BlobName, string ExecutionId)> markers;
        if (knownMarkers is not null)
        {
            markers = [.. knownMarkers];
        }
        else
        {
            markers = [];
            string instanceMarkerPrefix = $"{BlobNaming.PartitionActivePrefix(partition.PartitionId)}{BlobNaming.EncodeInstanceId(instanceId)}/";
            await foreach (BlobListItemData item in this.store
                .ListBlobsAsync(instanceMarkerPrefix, includeMetadata: false, cancellationToken)
                .ConfigureAwait(false))
            {
                if (BlobNaming.TryParseActiveMarkerPath(item.Name, partition.PartitionId, out _, out string execId))
                {
                    markers.Add((item.Name, execId));
                }
            }
        }

        // Fence any zombie old owner by downloading the latest blob, verifying epoch monotonicity (R05),
        // and bumping its ETag with our partition epoch.
        BlobDownloadData? instanceBlob;
        string fencedETag;
        while (true)
        {
            instanceBlob = await this.store.DownloadAsync(
                instanceBlobName,
                this.options.MaxHistoryBlobSizeBytes,
                cancellationToken).ConfigureAwait(false);

            if (instanceBlob is null)
            {
                // Orphan marker(s) whose instance blob does not exist: safe to delete immediately because cold creators
                // durably upload inbox/ StartOrchestration before creating active markers (W07).
                foreach ((string markerBlob, _) in markers)
                {
                    await this.store.DeleteBlobIfExistsAsync(markerBlob, leaseId: null, expectedETag: null, cancellationToken)
                        .ConfigureAwait(false);
                }

                return false;
            }

            // R05: Never downgrade a higher partition epoch! If another worker already took over at a higher epoch,
            // immediately fence our stale partition and abort recovery.
            long existingEpoch = BlobNaming.ReadEpoch(instanceBlob.Metadata);
            if (existingEpoch > partition.Epoch)
            {
                this.logger.LogWarning(
                    "Detected higher epoch ({ExistingEpoch} > {LocalEpoch}) on '{InstanceId}'; fencing stale partition {PartitionId}.",
                    existingEpoch,
                    partition.Epoch,
                    instanceId,
                    partition.PartitionId);
                await this.ReleaseOwnedPartitionAsync(partition.PartitionId, releaseLeaseInStorage: false)
                    .ConfigureAwait(false);
                return false;
            }

            // If already finalized (terminal metadata and no active markers), do not mutate its ETag.
            if (markers.Count == 0
                && BlobNaming.TryReadMetadataSummary(instanceBlob.Metadata, out InstanceMetadataSummary? termCheck)
                && IsTerminal(termCheck.Status))
            {
                return false;
            }

            Dictionary<string, string> epochMeta = new(instanceBlob.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["epoch"] = partition.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };

            try
            {
                fencedETag = await this.store.SetMetadataAsync(
                    instanceBlobName,
                    epochMeta,
                    leaseId: null,
                    expectedETag: instanceBlob.ETag,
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

        // Download any present active marker blobs for this instance.
        List<(string BlobName, string ExecutionId, string ETag, ActiveMarkerPayload Payload)> loadedMarkers = [];
        foreach ((string markerBlob, string markerExecId) in markers)
        {
            BlobDownloadData? mData = await this.store.DownloadAsync(
                markerBlob,
                this.options.MaxHistoryBlobSizeBytes,
                cancellationToken).ConfigureAwait(false);
            if (mData is not null)
            {
                ActiveMarkerPayload? parsed = NdjsonHistoryLogSerializer.DeserializeActiveMarker(mData.Content);
                if (parsed is not null)
                {
                    loadedMarkers.Add((markerBlob, markerExecId, mData.ETag, parsed));
                }
            }
        }

        long appendOffset = instanceBlob.ContentLength;
        int committedBlockCount = instanceBlob.CommittedBlockCount;
        string currentETag = fencedETag;
        IReadOnlyList<HistoryLogBatch> batches = this.serializer.Deserialize(instanceBlob.Content, out bool hasTruncatedTail);

        if (hasTruncatedTail)
        {
            ReadOnlyMemory<byte> recoveryMarker = this.serializer.GetTruncatedTailRecoveryMarker();
            if (!recoveryMarker.IsEmpty)
            {
                BlobWriteResult markerResult = await this.store.AppendBytesAsync(
                    instanceBlobName,
                    recoveryMarker,
                    currentETag,
                    appendOffset,
                    this.options.MaxAppendBlockSizeBytes,
                    cancellationToken).ConfigureAwait(false);
                currentETag = markerResult.ETag;
                appendOffset = markerResult.ContentLength;
                committedBlockCount = markerResult.CommittedBlockCount;
            }
        }

        ReconstructedLogState reconstructed = ReconstructFromBatches(batches);
        BlobNaming.TryReadMetadataSummary(instanceBlob.Metadata, out InstanceMetadataSummary? metadataSummary);

        string? currentExecId = reconstructed.ExecutionStarted?.OrchestrationInstance?.ExecutionId
            ?? metadataSummary?.ExecutionId;

        // Find the active marker matching the current executionId (if any) and delete any stale/uncommitted markers
        // (including any uncommitted next-generation ContinueAsNew marker left by a crash before blob reset).
        (string BlobName, string ExecutionId, string ETag, ActiveMarkerPayload Payload)? currentMarker = null;
        foreach (var entry in loadedMarkers)
        {
            if (string.IsNullOrEmpty(currentExecId)
                || string.Equals(entry.ExecutionId, currentExecId, StringComparison.Ordinal))
            {
                currentMarker = entry;
            }
            else
            {
                await this.store.DeleteBlobIfExistsAsync(entry.BlobName, leaseId: null, expectedETag: entry.ETag, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // V01: Replay ALL unacknowledged outbox messages from BOTH history AND currentMarker.PendingOutbox
        // across EVERY recovery case (Case 1 empty, Case 2 terminal, Case 3 active)!
        List<OutboxMessageRecord> combinedOutboxToReplay = [];
        HashSet<string> replayIds = new(StringComparer.Ordinal);
        if (currentMarker?.Payload.PendingOutbox is { Count: > 0 } markerPendingOutbox)
        {
            foreach (OutboxMessageRecord msg in markerPendingOutbox)
            {
                if (!reconstructed.AcknowledgedOutboxMessageIds.Contains(msg.MessageId) && replayIds.Add(msg.MessageId))
                {
                    combinedOutboxToReplay.Add(msg);
                }
            }
        }

        foreach (OutboxMessageRecord msg in reconstructed.OutboxMessagesToReplay)
        {
            if (replayIds.Add(msg.MessageId))
            {
                combinedOutboxToReplay.Add(msg);
            }
        }

        if (combinedOutboxToReplay.Count > 0)
        {
            await this.DeliverOutboxMessagesAsync(combinedOutboxToReplay, cancellationToken)
                .ConfigureAwait(false);
        }

        // Case 1: Empty committed history (Pending start, future StartAt, crash before Turn 1, OR crash right after
        // ContinueAsNew reset instances/{id} to 0 bytes with metadata.exec == nextExecId).
        if (reconstructed.CommittedEvents.Count == 0)
        {
            if (currentMarker?.Payload.PendingStart is not { } pendingStart)
            {
                if (currentMarker is { } orphan)
                {
                    await this.store.DeleteBlobIfExistsAsync(orphan.BlobName, leaseId: null, expectedETag: orphan.ETag, cancellationToken)
                        .ConfigureAwait(false);
                }

                return false;
            }

            string execId = pendingStart.OrchestrationInstance?.ExecutionId
                ?? (!string.IsNullOrEmpty(currentMarker.Value.ExecutionId) ? currentMarker.Value.ExecutionId : Guid.NewGuid().ToString("N"));
            DateTimeOffset createdAt = metadataSummary?.CreatedAt ?? pendingStart.Timestamp;

            ActiveInstanceState pendingState = new(
                partition.PartitionId,
                partition.Epoch,
                instanceId,
                instanceBlobName,
                pendingStart.Name,
                pendingStart.Version ?? string.Empty,
                execId,
                pendingStart.Input,
                pendingStart.Tags,
                pendingStart.ParentInstance,
                createdAt,
                createdAt,
                OrchestrationRuntimeStatus.Pending,
                currentETag,
                appendOffset,
                committedBlockCount,
                currentMarker.Value.ETag);

            foreach (string msgId in reconstructed.ProcessedMessageIds)
            {
                pendingState.RecordProcessedMessageId(msgId);
            }

            if (currentMarker.Value.Payload.RecentProcessedMessageIds is { Count: > 0 } carriedMsgIds)
            {
                pendingState.CarriedProcessedMessageIds = carriedMsgIds;
                foreach (string msgId in carriedMsgIds)
                {
                    pendingState.RecordProcessedMessageId(msgId);
                }
            }

            foreach (OutboxMessageRecord replayedMsg in combinedOutboxToReplay)
            {
                pendingState.PendingOutboxAcks.Enqueue(replayedMsg.MessageId);
            }

            if (!this.TryRegisterActiveInstance(partition, instanceId, pendingState))
            {
                return false;
            }

            if (pendingStart.ScheduledStartTimestamp is { } startAt && startAt > this.UtcNow())
            {
                this.ScheduleDelayedStart(
                    pendingState,
                    execId,
                    startAt,
                    pendingStart,
                    currentMarker.Value.Payload.CarryoverEvents,
                    reconstructed.TrailingUnprocessedInputs);
            }
            else
            {
                lock (pendingState.SyncRoot)
                {
                    pendingState.Inbox.Enqueue(new PendingInboxItem(pendingStart));
                    if (currentMarker.Value.Payload.CarryoverEvents is not null)
                    {
                        foreach (HistoryEvent ev in currentMarker.Value.Payload.CarryoverEvents)
                        {
                            pendingState.Inbox.Enqueue(new PendingInboxItem(ev));
                        }
                    }

                    foreach (HistoryEvent ev in reconstructed.TrailingUnprocessedInputs)
                    {
                        pendingState.Inbox.Enqueue(new PendingInboxItem(ev));
                    }
                }

                this.TriggerTurnLoop(pendingState);
            }

            return true;
        }

        // Case 2: Committed history is already terminal (crashed after AppendBlockAsync, before finalizing).
        // T06: Allow terminal finalization even if ExecutionStartedEvent was omitted on a legacy Turn-1 failure batch
        // by falling back to metadataSummary / currentMarker.
        if (reconstructed.ExecutionCompleted is { } completedEvent)
        {
            ExecutionStartedEvent? terminalStart = reconstructed.ExecutionStarted ?? currentMarker?.Payload.PendingStart;
            string termName = terminalStart?.Name ?? metadataSummary?.Name ?? string.Empty;
            string termVersion = terminalStart?.Version ?? metadataSummary?.Version ?? string.Empty;
            string termExecId = terminalStart?.OrchestrationInstance?.ExecutionId
                ?? metadataSummary?.ExecutionId
                ?? currentMarker?.ExecutionId
                ?? string.Empty;
            DateTimeOffset termCreatedAt = metadataSummary?.CreatedAt ?? terminalStart?.Timestamp ?? completedEvent.Timestamp;
            IReadOnlyDictionary<string, string>? termTags = terminalStart?.Tags ?? metadataSummary?.Tags;

            ActiveInstanceState terminalState = new(
                partition.PartitionId,
                partition.Epoch,
                instanceId,
                instanceBlobName,
                termName,
                termVersion,
                termExecId,
                terminalStart?.Input,
                termTags,
                terminalStart?.ParentInstance,
                termCreatedAt,
                completedEvent.Timestamp,
                completedEvent.OrchestrationStatus,
                currentETag,
                appendOffset,
                committedBlockCount,
                currentMarker?.ETag)
            {
                SerializedOutput = completedEvent.Result,
                SerializedCustomStatus = reconstructed.CustomStatus,
                FailureDetails = completedEvent.FailureDetails,
                CommittedOutput = completedEvent.Result,
                CommittedCustomStatus = reconstructed.CustomStatus,
                CommittedFailureDetails = completedEvent.FailureDetails,
            };

            if (terminalStart?.ParentInstance is { OrchestrationInstance: { } parentInst } parent)
            {
                OutboxMessageRecord parentDone = CreateSubOrchestrationCompletionOutbox(
                    sourceInstanceId: instanceId,
                    sourceExecutionId: termExecId,
                    parentInstanceId: parentInst.InstanceId,
                    parentExecutionId: parentInst.ExecutionId,
                    taskScheduledId: parent.TaskScheduledId,
                    status: completedEvent.OrchestrationStatus,
                    output: completedEvent.Result,
                    failure: completedEvent.FailureDetails);
                terminalState.UndeliveredOutbox[parentDone.MessageId] = parentDone;
            }

            await this.FinalizeTerminalInstanceLockedAsync(
                terminalState,
                completedEvent.OrchestrationStatus,
                completedEvent.Timestamp,
                cancellationToken).ConfigureAwait(false);
            return false;
        }

        ExecutionStartedEvent startedEvent = reconstructed.ExecutionStarted
            ?? throw new InvalidDataException($"Committed history for '{instanceId}' is missing ExecutionStartedEvent.");

        string recoveredExecutionId = startedEvent.OrchestrationInstance?.ExecutionId
            ?? metadataSummary?.ExecutionId
            ?? string.Empty;
        DateTimeOffset recoveredCreatedAt = metadataSummary?.CreatedAt ?? startedEvent.Timestamp;
        DateTimeOffset recoveredLastUpdated = reconstructed.CommittedEvents[^1].Timestamp;

        // Case 3: Non-terminal active orchestration (Running or Suspended).
        OrchestrationRuntimeStatus recoveredStatus = reconstructed.IsSuspended
            ? OrchestrationRuntimeStatus.Suspended
            : OrchestrationRuntimeStatus.Running;

        ActiveInstanceState state = new(
            partition.PartitionId,
            partition.Epoch,
            instanceId,
            instanceBlobName,
            startedEvent.Name,
            startedEvent.Version ?? string.Empty,
            recoveredExecutionId,
            startedEvent.Input,
            startedEvent.Tags,
            startedEvent.ParentInstance,
            recoveredCreatedAt,
            recoveredLastUpdated,
            recoveredStatus,
            currentETag,
            appendOffset,
            committedBlockCount,
            currentMarker?.ETag)
        {
            SerializedCustomStatus = reconstructed.CustomStatus,
            CommittedCustomStatus = reconstructed.CustomStatus,
        };
        state.History.AddRange(reconstructed.CommittedEvents);
        state.CommittedHistoryCount = reconstructed.CommittedEvents.Count;
        state.NextOutboxSequence = Math.Max(1, reconstructed.MaxSenderSequence + 1);
        state.LastOutboxTimestampUtc = reconstructed.MaxOutboxTimestampUtc;
        foreach (string childId in reconstructed.ChildInstanceIds)
        {
            state.ChildInstanceIds.Add(childId);
        }

        // U05 & V07: Restore BOTH marker-carried dedupe IDs from ContinueAsNew AND history-committed dedupe IDs!
        if (currentMarker?.Payload.RecentProcessedMessageIds is { Count: > 0 } carriedActiveMsgIds)
        {
            state.CarriedProcessedMessageIds = carriedActiveMsgIds;
            foreach (string msgId in carriedActiveMsgIds)
            {
                state.RecordProcessedMessageId(msgId);
            }
        }

        foreach (string msgId in reconstructed.ProcessedMessageIds)
        {
            state.RecordProcessedMessageId(msgId);
        }

        // Any replayed outbox messages (history or ContinueAsNew marker) we just delivered above can be acknowledged on the next turn commit.
        foreach (OutboxMessageRecord replayedMsg in combinedOutboxToReplay)
        {
            state.PendingOutboxAcks.Enqueue(replayedMsg.MessageId);
        }

        if (!this.TryRegisterActiveInstance(partition, instanceId, state))
        {
            return false;
        }

        if (reconstructed.TrailingUnprocessedInputs.Count > 0)
        {
            lock (state.SyncRoot)
            {
                foreach (HistoryEvent ev in reconstructed.TrailingUnprocessedInputs)
                {
                    state.Inbox.Enqueue(new PendingInboxItem(ev));
                }
            }
        }

        // Re-dispatch unresolved activities (at-least-once semantics).
        foreach (TaskScheduledEvent openActivity in reconstructed.OpenActivities)
        {
            ActivityExecutionRequest actReq = new(
                new OrchestrationInstance(state.InstanceId, state.ExecutionId),
                openActivity.Name,
                openActivity.Version,
                openActivity.EventId,
                openActivity.Input,
                openActivity.Tags,
                openActivity.ParentTraceContext);

            _ = Task.Run(() => this.DispatchActivityAsync(runtime, state, actReq), CancellationToken.None);
        }

        // Re-arm unresolved timers in memory.
        foreach (TimerCreatedEvent openTimer in reconstructed.OpenTimers)
        {
            this.ScheduleDurableTimer(state, state.ExecutionId, openTimer.EventId, openTimer.FireAt);
        }

        // Reconcile unresolved sub-orchestrations (R09: strictly verifies ParentInstance match!).
        foreach (SubOrchestrationInstanceCreatedEvent openSub in reconstructed.OpenSubOrchestrations)
        {
            if (openSub.Tags is not null
                && openSub.Tags.TryGetValue(FireAndForgetTag, out string? ff)
                && string.Equals(ff, "true", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await this.ReconcileOpenSubOrchestrationAsync(state, openSub, cancellationToken).ConfigureAwait(false);
        }

        this.TriggerTurnLoop(state);
        return true;
    }

    bool TryRegisterActiveInstance(OwnedPartitionState partition, string instanceId, ActiveInstanceState state)
    {
        if (partition.IsFenced)
        {
            state.MarkFenced();
            return false;
        }

        // T04: If another active state is already registered, fence the losing state and return false so it never dispatches work.
        if (!this.activeInstances.TryAdd(instanceId, state))
        {
            state.MarkFenced();
            return false;
        }

        // Re-check partition fencing after insertion to prevent leaks after ReleaseOwnedPartitionAsync.
        if (partition.IsFenced)
        {
            this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(instanceId, state));
            state.MarkFenced();
            return false;
        }

        return true;
    }

    async Task ReconcileOpenSubOrchestrationAsync(
        ActiveInstanceState parentState,
        SubOrchestrationInstanceCreatedEvent openSub,
        CancellationToken cancellationToken)
    {
        string childBlobName = this.GetInstanceBlobName(openSub.InstanceId);
        BlobPropertiesData? childProps = await this.store.GetPropertiesAsync(childBlobName, cancellationToken)
            .ConfigureAwait(false);

        if (childProps is not null
            && BlobNaming.TryReadMetadataSummary(childProps.Metadata, out InstanceMetadataSummary? childSummary)
            && IsTerminal(childSummary.Status))
        {
            BlobDownloadData? childDownload = await this.store
                .DownloadAsync(childBlobName, this.options.MaxHistoryBlobSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            if (childDownload is not null)
            {
                IReadOnlyList<HistoryLogBatch> childBatches = this.serializer.Deserialize(childDownload.Content, out _);
                ReconstructedLogState childState = ReconstructFromBatches(childBatches);

                // R09: Only synthesize completion if this terminal child actually belongs to THIS parent execution and task ID!
                ParentInstanceInfo? childParent = childState.ExecutionStarted?.ParentInstance;
                bool belongsToThisParent = childParent is not null
                    && childParent.TaskScheduledId == openSub.EventId
                    && string.Equals(childParent.OrchestrationInstance?.InstanceId, parentState.InstanceId, StringComparison.Ordinal)
                    && string.Equals(childParent.OrchestrationInstance?.ExecutionId, parentState.ExecutionId, StringComparison.Ordinal);

                if (belongsToThisParent && childState.ExecutionCompleted is { } childCompleted)
                {
                    DateTimeOffset now = this.UtcNow();
                    HistoryEvent completionEvent = childCompleted.OrchestrationStatus == OrchestrationRuntimeStatus.Completed
                        ? new SubOrchestrationInstanceCompletedEvent(-1, now, openSub.EventId, childCompleted.Result)
                        : new SubOrchestrationInstanceFailedEvent(
                            -1,
                            now,
                            openSub.EventId,
                            childCompleted.FailureDetails ?? new TaskFailureDetails(
                                "SubOrchestrationFailed",
                                $"Sub-orchestration ended with status '{childCompleted.OrchestrationStatus}'.",
                                StackTrace: null,
                                InnerFailure: null,
                                Properties: null));

                    lock (parentState.SyncRoot)
                    {
                        if (!HasSubOrchestrationCompletion(parentState, openSub.EventId))
                        {
                            parentState.Inbox.Enqueue(new PendingInboxItem(completionEvent));
                        }
                    }
                }
            }
        }
    }

    void ScheduleDelayedStart(
        ActiveInstanceState state,
        string executionId,
        DateTimeOffset startAt,
        ExecutionStartedEvent startedEvent,
        IReadOnlyList<HistoryEvent>? carryoverEvents,
        IReadOnlyList<HistoryEvent>? additionalInputs)
    {
        lock (state.SyncRoot)
        {
            state.IsAwaitingScheduledStart = true;
            state.PendingScheduledStart = startedEvent;
        }

        TimeSpan delay = startAt - this.UtcNow();
        if (delay <= TimeSpan.Zero)
        {
            this.EnqueueDelayedStart(state, executionId, startedEvent, carryoverEvents, additionalInputs);
            return;
        }

        TimeSpan maxTimerDelay = TimeSpan.FromDays(45);
        TimeSpan nextDue = delay > maxTimerDelay ? maxTimerDelay : delay;

        ITimer? timerRef = null;
        timerRef = this.options.TimeProvider.CreateTimer(
            _ =>
            {
                if (timerRef is not null)
                {
                    state.UntrackAndDisposeTimer(timerRef);
                }

                if (state.IsFenced || !string.Equals(state.ExecutionId, executionId, StringComparison.Ordinal))
                {
                    return;
                }

                if (startAt > this.UtcNow())
                {
                    this.ScheduleDelayedStart(state, executionId, startAt, startedEvent, carryoverEvents, additionalInputs);
                }
                else
                {
                    this.EnqueueDelayedStart(state, executionId, startedEvent, carryoverEvents, additionalInputs);
                }
            },
            state: null,
            dueTime: nextDue,
            period: Timeout.InfiniteTimeSpan);

        state.TrackTimer(timerRef);
    }

    void EnqueueDelayedStart(
        ActiveInstanceState state,
        string executionId,
        ExecutionStartedEvent startedEvent,
        IReadOnlyList<HistoryEvent>? carryoverEvents,
        IReadOnlyList<HistoryEvent>? additionalInputs)
    {
        lock (state.SyncRoot)
        {
            if (state.IsFenced
                || IsTerminal(state.Status)
                || !state.IsAwaitingScheduledStart
                || !string.Equals(state.ExecutionId, executionId, StringComparison.Ordinal))
            {
                return;
            }

            state.IsAwaitingScheduledStart = false;
            state.PendingScheduledStart = null;
            state.Inbox.Enqueue(new PendingInboxItem(startedEvent));
            if (carryoverEvents is not null)
            {
                foreach (HistoryEvent ev in carryoverEvents)
                {
                    state.Inbox.Enqueue(new PendingInboxItem(ev));
                }
            }

            if (additionalInputs is not null)
            {
                foreach (HistoryEvent ev in additionalInputs)
                {
                    state.Inbox.Enqueue(new PendingInboxItem(ev));
                }
            }

            if (state.PreStartBuffer.Count > 0)
            {
                foreach (PendingInboxItem buffered in state.PreStartBuffer)
                {
                    state.Inbox.Enqueue(buffered);
                }

                state.PreStartBuffer.Clear();
            }
        }

        this.TriggerTurnLoop(state);
    }

    internal static ReconstructedLogState ReconstructFromBatches(IReadOnlyList<HistoryLogBatch> batches)
    {
        List<HistoryEvent> committed = [];
        List<HistoryEvent> trailingUnprocessed = [];
        string? customStatus = null;
        ExecutionStartedEvent? started = null;
        ExecutionCompletedEvent? completed = null;
        bool isSuspended = false;

        Dictionary<int, TaskScheduledEvent> openActivities = [];
        Dictionary<int, TimerCreatedEvent> openTimers = [];
        Dictionary<int, SubOrchestrationInstanceCreatedEvent> openSubs = [];
        HashSet<string> childInstanceIds = new(StringComparer.Ordinal);
        Dictionary<int, string> openSubStartMessageIds = [];
        Dictionary<string, string> openEntityCallMessageIds = new(StringComparer.Ordinal);
        Dictionary<string, string> openEntityLockMessageIds = new(StringComparer.Ordinal);
        Dictionary<string, OutboxMessageRecord> unacknowledgedOutbox = new(StringComparer.Ordinal);
        HashSet<string> acknowledgedOutboxIds = new(StringComparer.Ordinal);
        HashSet<string> processedMessageIds = new(StringComparer.Ordinal);
        long maxSenderSequence = 0;
        DateTimeOffset maxOutboxTimestamp = default;

        foreach (HistoryLogBatch batch in batches)
        {
            if (batch.ProcessedMessageIds is { Count: > 0 })
            {
                foreach (string msgId in batch.ProcessedMessageIds)
                {
                    processedMessageIds.Add(msgId);
                }
            }

            if (batch.AcknowledgedOutboxMessageIds is { Count: > 0 })
            {
                foreach (string ackedId in batch.AcknowledgedOutboxMessageIds)
                {
                    acknowledgedOutboxIds.Add(ackedId);
                    unacknowledgedOutbox.Remove(ackedId);
                }
            }

            if (batch.IsUnprocessedInput)
            {
                trailingUnprocessed.AddRange(batch.Events);
                continue;
            }

            // A committed turn consumes any prior unprocessed input batches.
            trailingUnprocessed.Clear();

            if (batch.HasCustomStatusUpdate)
            {
                customStatus = batch.CustomStatus;
            }

            // T01: Retain ALL committed outbox messages across coalesced and multi-turn histories until durably acknowledged!
            if (batch.OutboxMessages is { Count: > 0 })
            {
                foreach (OutboxMessageRecord msg in batch.OutboxMessages)
                {
                    if (msg.SenderSequence > maxSenderSequence)
                    {
                        maxSenderSequence = msg.SenderSequence;
                    }

                    DateTimeOffset msgTs = msg.Event?.Timestamp ?? msg.StartEvent?.Timestamp ?? default;
                    if (msgTs > maxOutboxTimestamp)
                    {
                        maxOutboxTimestamp = msgTs;
                    }

                    unacknowledgedOutbox[msg.MessageId] = msg;
                    if (msg.Kind == MessageKinds.StartOrchestration && msg.StartEvent?.ParentInstance is { } pInfo)
                    {
                        openSubStartMessageIds[pInfo.TaskScheduledId] = msg.MessageId;
                    }
                    else if (msg.Kind == MessageKinds.EntityCall && msg.Event is EntityOperationCalledEvent callEv)
                    {
                        openEntityCallMessageIds[callEv.RequestId] = msg.MessageId;
                    }
                    else if (msg.Kind == MessageKinds.EntityLockRequest && msg.Event is EntityLockRequestedEvent lockEv)
                    {
                        openEntityLockMessageIds[lockEv.CriticalSectionId] = msg.MessageId;
                    }
                }
            }

            foreach (HistoryEvent ev in batch.Events)
            {
                committed.Add(ev);
                if (ev.Timestamp > maxOutboxTimestamp)
                {
                    maxOutboxTimestamp = ev.Timestamp;
                }

                switch (ev)
                {
                    case ExecutionStartedEvent s:
                        started = s;
                        break;
                    case ExecutionCompletedEvent c:
                        completed = c;
                        break;
                    case ExecutionSuspendedEvent:
                        isSuspended = true;
                        break;
                    case ExecutionResumedEvent:
                        isSuspended = false;
                        break;
                    case TaskScheduledEvent ts:
                        openActivities[ts.EventId] = ts;
                        break;
                    case TaskCompletedEvent tc:
                        openActivities.Remove(tc.TaskScheduledId);
                        break;
                    case TaskFailedEvent tf:
                        openActivities.Remove(tf.TaskScheduledId);
                        break;
                    case TimerCreatedEvent timerCreated:
                        openTimers[timerCreated.EventId] = timerCreated;
                        break;
                    case TimerFiredEvent timerFired:
                        openTimers.Remove(timerFired.TimerId);
                        break;
                    case SubOrchestrationInstanceCreatedEvent subCreated:
                        openSubs[subCreated.EventId] = subCreated;
                        childInstanceIds.Add(subCreated.InstanceId);
                        break;
                    case SubOrchestrationInstanceCompletedEvent subCompleted:
                        openSubs.Remove(subCompleted.TaskScheduledId);
                        if (openSubStartMessageIds.Remove(subCompleted.TaskScheduledId, out string? doneSubMsgId))
                        {
                            unacknowledgedOutbox.Remove(doneSubMsgId);
                        }

                        break;
                    case SubOrchestrationInstanceFailedEvent subFailed:
                        openSubs.Remove(subFailed.TaskScheduledId);
                        if (openSubStartMessageIds.Remove(subFailed.TaskScheduledId, out string? failedSubMsgId))
                        {
                            unacknowledgedOutbox.Remove(failedSubMsgId);
                        }

                        break;
                    case EntityOperationCompletedEvent entityCompleted:
                        if (openEntityCallMessageIds.Remove(entityCompleted.RequestId, out string? doneCallMsgId))
                        {
                            unacknowledgedOutbox.Remove(doneCallMsgId);
                        }

                        break;
                    case EntityOperationFailedEvent entityFailed:
                        if (openEntityCallMessageIds.Remove(entityFailed.RequestId, out string? failedCallMsgId))
                        {
                            unacknowledgedOutbox.Remove(failedCallMsgId);
                        }

                        break;
                    case EntityLockGrantedEvent lockGranted:
                        if (openEntityLockMessageIds.Remove(lockGranted.CriticalSectionId, out string? doneLockMsgId))
                        {
                            unacknowledgedOutbox.Remove(doneLockMsgId);
                        }

                        break;
                }
            }
        }

        return new ReconstructedLogState(
            CommittedEvents: committed,
            TrailingUnprocessedInputs: trailingUnprocessed,
            CustomStatus: customStatus,
            ExecutionStarted: started,
            ExecutionCompleted: completed,
            IsSuspended: isSuspended,
            OpenActivities: [.. openActivities.Values],
            OpenTimers: [.. openTimers.Values],
            OpenSubOrchestrations: [.. openSubs.Values],
            ChildInstanceIds: childInstanceIds,
            OutboxMessagesToReplay: [.. unacknowledgedOutbox.Values],
            ProcessedMessageIds: processedMessageIds,
            AcknowledgedOutboxMessageIds: acknowledgedOutboxIds,
            MaxSenderSequence: maxSenderSequence,
            MaxOutboxTimestampUtc: maxOutboxTimestamp);
    }

    internal sealed record ReconstructedLogState(
        IReadOnlyList<HistoryEvent> CommittedEvents,
        IReadOnlyList<HistoryEvent> TrailingUnprocessedInputs,
        string? CustomStatus,
        ExecutionStartedEvent? ExecutionStarted,
        ExecutionCompletedEvent? ExecutionCompleted,
        bool IsSuspended,
        IReadOnlyList<TaskScheduledEvent> OpenActivities,
        IReadOnlyList<TimerCreatedEvent> OpenTimers,
        IReadOnlyList<SubOrchestrationInstanceCreatedEvent> OpenSubOrchestrations,
        IReadOnlySet<string> ChildInstanceIds,
        IReadOnlyList<OutboxMessageRecord> OutboxMessagesToReplay,
        IReadOnlySet<string> ProcessedMessageIds,
        IReadOnlySet<string> AcknowledgedOutboxMessageIds,
        long MaxSenderSequence = 0,
        DateTimeOffset MaxOutboxTimestampUtc = default);
}
