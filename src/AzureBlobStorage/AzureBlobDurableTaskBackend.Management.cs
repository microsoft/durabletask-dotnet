// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.History;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    /// <summary>
    /// Creates and starts a new orchestration instance.
    /// When the worker is active in-process and no future <paramref name="scheduledStartTime"/> is specified,
    /// Turn 1 is executed immediately and coalesced with <see cref="ExecutionStartedEvent"/> into a single
    /// <c>AppendBlock</c> commit for minimal latency.
    /// </summary>
    internal async Task<string> CreateOrchestrationCoreAsync(
        string name,
        string? version,
        string instanceId,
        string? serializedInput,
        IReadOnlyDictionary<string, string>? tags,
        DateTimeOffset? scheduledStartTime,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses,
        ParentInstanceInfo? parentInstance,
        TraceContext? parentTraceContext,
        CancellationToken cancellationToken)
    {
        BlobNaming.ValidateInstanceId(instanceId);
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        int partitionId = BlobNaming.GetPartitionId(instanceId, this.options.PartitionCount);
        if (this.TryGetOwnedReadyPartition(partitionId, out OwnedPartitionState partition))
        {
            return await this.CreateOrchestrationLocalOwnedAsync(
                partition,
                name,
                version,
                instanceId,
                serializedInput,
                tags,
                scheduledStartTime,
                dedupeStatuses,
                parentInstance,
                parentTraceContext,
                sourceMessageId: null,
                cancellationToken).ConfigureAwait(false);
        }

        // Cold client or non-owning worker (R07):
        // - For a brand-new ID: write per-execution active marker first (ifNoneMatch: true), create Pending blob
        //   atomically (ifNoneMatch: true) so GetInstanceAsync immediately sees Pending, and enqueue start inbox message.
        // - If instances/{id} ALREADY exists: NEVER mutate instances/{id} or active/ directly without holding the
        //   partition lease; perform a read-only dedupe check and route through inbox/pNNN/ to the partition owner.
        DateTimeOffset now = this.UtcNow();
        string executionId = Guid.NewGuid().ToString("N");
        string normalizedVersion = version ?? string.Empty;
        string instanceBlobName = this.GetInstanceBlobName(instanceId);
        string activeBlobName = BlobNaming.ActiveBlobName(partitionId, instanceId, executionId);

        ExecutionStartedEvent startedEvent = new(
            EventId: -1,
            Timestamp: now,
            Name: name,
            Version: normalizedVersion,
            Input: serializedInput,
            OrchestrationInstance: new OrchestrationInstance(instanceId, executionId),
            ParentInstance: parentInstance,
            ScheduledStartTimestamp: scheduledStartTime,
            ParentTraceContext: parentTraceContext,
            Tags: tags);

        ActiveMarkerPayload seedPayload = new(
            ExecutionId: executionId,
            PendingStart: startedEvent,
            CarryoverEvents: null);
        ReadOnlyMemory<byte> seedBytes = NdjsonHistoryLogSerializer.SerializeActiveMarker(seedPayload);

        string messageId = $"start-{executionId}";
        InboxMessagePayload payload = new(
            MessageId: messageId,
            Kind: MessageKinds.StartOrchestration,
            TargetInstanceId: instanceId,
            StartEvent: startedEvent,
            DedupeStatuses: dedupeStatuses is not null ? [.. dedupeStatuses] : null);
        ReadOnlyMemory<byte> inboxBytes = NdjsonHistoryLogSerializer.SerializeInboxMessage(payload);

        // T10: Reject oversized cold-client markers/messages before writing them so workers never enter a poison-blob retry loop.
        if (seedBytes.Length > this.options.MaxHistoryBlobSizeBytes
            || inboxBytes.Length > this.options.MaxHistoryBlobSizeBytes)
        {
            throw new ArgumentException(
                $"Serialized start payload for instance '{instanceId}' ({Math.Max(seedBytes.Length, inboxBytes.Length)} bytes) " +
                $"exceeds MaxHistoryBlobSizeBytes ({this.options.MaxHistoryBlobSizeBytes} bytes).",
                nameof(serializedInput));
        }

        Dictionary<string, string> pendingMetadata = BlobNaming.CreateBlobMetadata(
            instanceId,
            name,
            normalizedVersion,
            executionId,
            OrchestrationRuntimeStatus.Pending,
            now,
            now,
            tags);

        // W07: Upload inbox start command FIRST so even if concurrent recovery cleans up the active marker between
        // active upload and CreateAppendBlobAsync, the partition owner still receives and adopts the pending start!
        string inboxBlobName = BlobNaming.InboxBlobName(partitionId, now, MessageKinds.StartOrchestration, executionId);
        string inboxETag = await this.store.UploadBlockBlobAsync(
            inboxBlobName,
            inboxBytes,
            metadata: null,
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);

        string activeETag;
        try
        {
            activeETag = await this.store.UploadBlockBlobAsync(
                activeBlobName,
                seedBytes,
                metadata: null,
                ifNoneMatch: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (BlobAlreadyExistsException)
        {
            // The partition owner already drained inboxBlobName and created activeBlobName for this executionId.
            return instanceId;
        }

        try
        {
            await this.store.CreateAppendBlobAsync(
                instanceBlobName,
                pendingMetadata,
                expectedETag: null,
                ifNoneMatch: true,
                cancellationToken,
                contentType: this.instanceBlobContentType).ConfigureAwait(false);
        }
        catch (BlobAlreadyExistsException)
        {
            // Check existing blob properties BEFORE deleting activeBlobName or enforcing dedupe:
            // the partition owner may have already drained inboxBlobName and started THIS executionId.
            BlobPropertiesData? existingProps = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (existingProps is not null
                && BlobNaming.TryReadMetadataSummary(existingProps.Metadata, out InstanceMetadataSummary? existingSummary))
            {
                if (string.Equals(existingSummary.ExecutionId, executionId, StringComparison.Ordinal))
                {
                    return instanceId;
                }

                // A different execution currently owns instances/{id}: remove our unused marker using its ETag so
                // that if the partition owner concurrently adopts and bumps the marker ETag, HTTP 412 preserves it.
                try
                {
                    await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: activeETag, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (BlobLeaseFencedException)
                {
                }

                if (!this.IsLogicallyExpired(existingSummary)
                    && ShouldDedupe(existingSummary.Status, dedupeStatuses))
                {
                    try
                    {
                        await this.store.DeleteBlobIfExistsAsync(inboxBlobName, leaseId: null, expectedETag: inboxETag, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (BlobLeaseFencedException)
                    {
                    }

                    throw new OrchestrationAlreadyExistsException(
                        $"An orchestration instance with ID '{instanceId}' already exists with status '{existingSummary.Status}'.");
                }
            }
            else
            {
                try
                {
                    await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: activeETag, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (BlobLeaseFencedException)
                {
                }
            }
        }

        return instanceId;
    }

    internal async Task<string> CreateOrchestrationLocalOwnedAsync(
        OwnedPartitionState partition,
        string name,
        string? version,
        string instanceId,
        string? serializedInput,
        IReadOnlyDictionary<string, string>? tags,
        DateTimeOffset? scheduledStartTime,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses,
        ParentInstanceInfo? parentInstance,
        TraceContext? parentTraceContext,
        string? sourceMessageId,
        CancellationToken cancellationToken,
        string? preassignedExecutionId = null,
        bool isInboxRedelivery = false,
        DateTimeOffset? originalTimestamp = null)
    {
        DateTimeOffset now = this.UtcNow();
        DateTimeOffset eventTimestamp = originalTimestamp ?? now;
        string executionId = !string.IsNullOrEmpty(preassignedExecutionId)
            ? preassignedExecutionId
            : Guid.NewGuid().ToString("N");
        string normalizedVersion = version ?? string.Empty;
        string instanceBlobName = this.GetInstanceBlobName(instanceId);
        string activeBlobName = BlobNaming.ActiveBlobName(partition.PartitionId, instanceId, executionId);

        bool isDelayedStart = scheduledStartTime is { } startAtCheck && startAtCheck > now;
        OrchestrationRuntimeStatus initialStatus = isDelayedStart
            ? OrchestrationRuntimeStatus.Pending
            : OrchestrationRuntimeStatus.Running;

        Dictionary<string, string> initialMetadata = BlobNaming.CreateBlobMetadata(
            instanceId,
            name,
            normalizedVersion,
            executionId,
            initialStatus,
            now,
            now,
            tags,
            partition.Epoch);

        ExecutionStartedEvent startedEvent = new(
            EventId: -1,
            Timestamp: eventTimestamp,
            Name: name,
            Version: normalizedVersion,
            Input: serializedInput,
            OrchestrationInstance: new OrchestrationInstance(instanceId, executionId),
            ParentInstance: parentInstance,
            ScheduledStartTimestamp: scheduledStartTime,
            ParentTraceContext: parentTraceContext,
            Tags: tags);

        ActiveMarkerPayload seedPayload = new(
            ExecutionId: executionId,
            PendingStart: startedEvent,
            CarryoverEvents: null);
        ReadOnlyMemory<byte> seedBytes = NdjsonHistoryLogSerializer.SerializeActiveMarker(seedPayload);

        // W03: Validate active marker size against MaxHistoryBlobSizeBytes before uploading (especially critical for
        // delayed starts, which return immediately and rely on marker download during crash recovery).
        if (seedBytes.Length > this.options.MaxHistoryBlobSizeBytes)
        {
            throw new ArgumentException(
                $"Serialized start marker for instance '{instanceId}' ({seedBytes.Length} bytes) " +
                $"exceeds MaxHistoryBlobSizeBytes ({this.options.MaxHistoryBlobSizeBytes} bytes).",
                nameof(serializedInput));
        }

        // Check activeInstances before writing activeBlobName so duplicate inbox redeliveries for an already
        // running local execution never overwrite its live ActiveBlobETag.
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? alreadyRunning)
            && !alreadyRunning.IsFenced
            && string.Equals(alreadyRunning.ExecutionId, executionId, StringComparison.Ordinal))
        {
            return instanceId;
        }

        // R01: Per-execution active marker path prevents two creators or generations from clobbering each other's
        // markers. Overwriting with ifNoneMatch: false intentionally bumps the marker ETag if a cold/non-owning
        // creator uploaded it first, so any stale cold-client cleanup (If-Match: oldETag) fails safely with HTTP 412.
        string activeBlobETag = await this.store.UploadBlockBlobAsync(
            activeBlobName,
            seedBytes,
            metadata: null,
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);
        bool createdActiveMarker = true;

        BlobWriteResult writeResult;
        try
        {
            writeResult = await this.store.CreateAppendBlobAsync(
                instanceBlobName,
                initialMetadata,
                expectedETag: null,
                ifNoneMatch: true,
                cancellationToken,
                contentType: this.instanceBlobContentType).ConfigureAwait(false);
        }
        catch (BlobAlreadyExistsException)
        {
            // W01: Always check whether the existing blob already belongs to THIS executionId (for example, after an
            // Azure SDK retry on a dropped response turned a committed CreateAppendBlob into HTTP 412) BEFORE treating
            // it as a collision or deleting our active marker!
            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? existingActive)
                && !existingActive.IsFenced
                && string.Equals(existingActive.ExecutionId, executionId, StringComparison.Ordinal))
            {
                if (createdActiveMarker && !string.Equals(existingActive.ActiveBlobETag, activeBlobETag, StringComparison.Ordinal))
                {
                    await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: activeBlobETag, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                return instanceId;
            }

            BlobPropertiesData? existingProps = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (existingProps is not null
                && BlobNaming.TryReadMetadataSummary(existingProps.Metadata, out InstanceMetadataSummary? existingSummary))
            {
                if (string.Equals(existingSummary.ExecutionId, executionId, StringComparison.Ordinal))
                {
                    if (existingProps.ContentLength > 0)
                    {
                        if (IsTerminal(existingSummary.Status))
                        {
                            if (createdActiveMarker)
                            {
                                await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: activeBlobETag, CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            // Keep the active marker intact and recover the non-terminal execution.
                            await this.RecoverSingleInstanceInPartitionAsync(partition, instanceId, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        return instanceId;
                    }

                    string adoptedETag = await this.store.SetMetadataAsync(
                        instanceBlobName,
                        initialMetadata,
                        leaseId: null,
                        expectedETag: existingProps.ETag,
                        cancellationToken).ConfigureAwait(false);
                    writeResult = new BlobWriteResult(adoptedETag, 0, 0);
                    goto ProceedWithStart;
                }

                // U09: Always verify exact ParentInstance identity before treating an existing child as a replay
                // (never short-circuit on CreatedAt timestamp, which could mask an unrelated colliding instance!).
                if (!string.IsNullOrEmpty(preassignedExecutionId) && isInboxRedelivery && parentInstance is not null)
                {
                    bool alreadyBelongsToParent = false;
                    if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? liveChild)
                        && !liveChild.IsFenced
                        && IsSameParent(liveChild.ParentInstance, parentInstance))
                    {
                        alreadyBelongsToParent = true;
                    }
                    else
                    {
                        BlobDownloadData? existingBlob = await this.store
                            .DownloadAsync(instanceBlobName, this.options.MaxHistoryBlobSizeBytes, cancellationToken)
                            .ConfigureAwait(false);
                        if (existingBlob is not null)
                        {
                            ReconstructedLogState existingLog = ReconstructFromBatches(
                                this.serializer.Deserialize(existingBlob.Content, out _));
                            ParentInstanceInfo? existingParent = existingLog.ExecutionStarted?.ParentInstance;
                            if (existingParent is null && !string.IsNullOrEmpty(existingSummary.ExecutionId))
                            {
                                BlobDownloadData? existingMarker = await this.store.DownloadAsync(
                                    BlobNaming.ActiveBlobName(partition.PartitionId, instanceId, existingSummary.ExecutionId),
                                    this.options.MaxHistoryBlobSizeBytes,
                                    cancellationToken).ConfigureAwait(false);
                                existingParent = existingMarker is not null
                                    ? NdjsonHistoryLogSerializer.DeserializeActiveMarker(existingMarker.Content)?.PendingStart?.ParentInstance
                                    : null;
                            }

                            alreadyBelongsToParent = IsSameParent(existingParent, parentInstance);
                        }
                    }

                    if (alreadyBelongsToParent)
                    {
                        if (createdActiveMarker)
                        {
                            await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: activeBlobETag, CancellationToken.None)
                                .ConfigureAwait(false);
                        }

                        return instanceId;
                    }
                }
            }

            try
            {
                writeResult = await this.ValidateDedupeAndResetExistingAsync(
                    instanceId,
                    instanceBlobName,
                    initialMetadata,
                    dedupeStatuses,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OrchestrationAlreadyExistsException)
            {
                if (createdActiveMarker)
                {
                    await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: activeBlobETag, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                throw;
            }
            catch
            {
                // Only delete activeBlobName if we can confirm the reset did NOT commit this executionId to
                // instances/{id}; otherwise keep the marker so partition recovery can recover the execution.
                if (createdActiveMarker)
                {
                    try
                    {
                        BlobPropertiesData? currentProps = await this.store
                            .GetPropertiesAsync(instanceBlobName, CancellationToken.None)
                            .ConfigureAwait(false);
                        bool resetCommitted = currentProps is not null
                            && BlobNaming.TryReadMetadataSummary(currentProps.Metadata, out InstanceMetadataSummary? currentSummary)
                            && string.Equals(currentSummary.ExecutionId, executionId, StringComparison.Ordinal);
                        if (!resetCommitted)
                        {
                            await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, expectedETag: activeBlobETag, CancellationToken.None)
                                .ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        // Leave marker in place if verification fails; recovery cleans up uncommitted markers.
                    }
                }

                throw;
            }
        }

    ProceedWithStart:
        if (partition.IsFenced)
        {
            throw new BlobLeaseFencedException($"Partition {partition.PartitionId} was fenced while starting '{instanceId}'.");
        }

        ActiveInstanceState state = new(
            partition.PartitionId,
            partition.Epoch,
            instanceId,
            instanceBlobName,
            name,
            normalizedVersion,
            executionId,
            serializedInput,
            tags,
            parentInstance,
            createdAt: now,
            lastUpdatedAt: now,
            status: initialStatus,
            etag: writeResult.ETag,
            appendOffset: 0,
            committedBlockCount: 0,
            activeBlobETag: activeBlobETag,
            initialCommittedStatus: OrchestrationRuntimeStatus.Pending);

        this.activeInstances[instanceId] = state;

        // R05: Re-check partition fencing after insertion to prevent post-fence leaks into activeInstances.
        if (partition.IsFenced)
        {
            this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(instanceId, state));
            state.MarkFenced();
            throw new BlobLeaseFencedException($"Partition {partition.PartitionId} was fenced during registration of '{instanceId}'.");
        }

        if (isDelayedStart && scheduledStartTime is { } startAt)
        {
            this.ScheduleDelayedStart(state, executionId, startAt, startedEvent, carryoverEvents: null, additionalInputs: null);
            return instanceId;
        }

        // Execute Turn 1 in memory immediately (dispatching Activity 1 concurrently!) and await Turn 1's
        // background AppendBlock persistence barrier so ScheduleNew never returns before durability.
        TaskCompletionSource turn1Persisted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await state.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (state.AppendOffset == 0 && !state.IsFenced)
            {
                List<PendingInboxItem> turn1Items = [new PendingInboxItem(startedEvent, turn1Persisted, MessageId: sourceMessageId)];
                await this.ExecuteAndCommitTurnLockedAsync(state, turn1Items, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                turn1Persisted.TrySetResult();
            }
        }
        finally
        {
            state.TurnGate.Release();
        }

        this.TriggerTurnLoop(state);
        await turn1Persisted.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return instanceId;
    }

    async Task<BlobWriteResult> ValidateDedupeAndResetExistingAsync(
        string instanceId,
        string instanceBlobName,
        Dictionary<string, string> initialMetadata,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            OrchestrationRuntimeStatus existingStatus;
            string? expectedETag = null;
            bool isLogicallyExpired = false;
            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? ownedState) && !ownedState.IsFenced)
            {
                // U07: Read durable CommittedStatus (never speculative Status) so uncommitted terminal runs are not overwritten.
                existingStatus = ownedState.CommittedStatus;
                expectedETag = ownedState.ETag;
            }
            else
            {
                BlobPropertiesData? existingProps = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                    .ConfigureAwait(false);
                if (existingProps is null)
                {
                    try
                    {
                        return await this.store.CreateAppendBlobAsync(
                            instanceBlobName,
                            initialMetadata,
                            expectedETag: null,
                            ifNoneMatch: true,
                            cancellationToken,
                            contentType: this.instanceBlobContentType).ConfigureAwait(false);
                    }
                    catch (BlobAlreadyExistsException)
                    {
                        continue;
                    }
                }

                if (BlobNaming.TryReadMetadataSummary(existingProps.Metadata, out InstanceMetadataSummary? summary))
                {
                    existingStatus = summary.Status;
                    isLogicallyExpired = this.IsLogicallyExpired(summary);
                }
                else
                {
                    existingStatus = OrchestrationRuntimeStatus.Running;
                }

                expectedETag = existingProps.ETag;
            }

            if (!isLogicallyExpired && ShouldDedupe(existingStatus, dedupeStatuses))
            {
                throw new OrchestrationAlreadyExistsException(
                    $"An orchestration instance with ID '{instanceId}' already exists with status '{existingStatus}'.");
            }

            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? previousOwned) && !previousOwned.IsFenced)
            {
                // U07: Acquire TurnGate -> FlushGate before fencing and replacing so no in-flight flush races with reset.
                await previousOwned.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await previousOwned.FlushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (ShouldDedupe(previousOwned.CommittedStatus, dedupeStatuses))
                        {
                            throw new OrchestrationAlreadyExistsException(
                                $"An orchestration instance with ID '{instanceId}' already exists with status '{previousOwned.CommittedStatus}'.");
                        }

                        // H4: Release any committed entity locks held by the superseded execution before resetting its blob!
                        List<(string CsId, string? OwnerExecId, string TargetEntity)> heldLocks = CollectUnreleasedLocks(
                            previousOwned.History,
                            Math.Min(previousOwned.CommittedHistoryCount, previousOwned.History.Count));
                        if (heldLocks.Count > 0)
                        {
                            DateTimeOffset unlockTime = this.UtcNow();
                            foreach ((string csId, string? ownerExecId, string targetEntity) in heldLocks)
                            {
                                EntityUnlockSentEvent unlockEv = new(
                                    EventId: -1,
                                    Timestamp: unlockTime,
                                    CriticalSectionId: csId,
                                    ParentInstanceId: previousOwned.InstanceId,
                                    TargetInstanceId: targetEntity)
                                {
                                    ParentExecutionId = ownerExecId ?? previousOwned.ExecutionId,
                                };
                                OutboxMessageRecord unlockOutbox = new(
                                    MessageId: $"{previousOwned.ExecutionId}-reset-unlock-{Guid.NewGuid():N}",
                                    Kind: MessageKinds.EntityUnlock,
                                    TargetInstanceId: targetEntity,
                                    Event: unlockEv);
                                await this.DeliverOutboxMessageAsync(unlockOutbox, cancellationToken, allowLocalFastPath: false)
                                    .ConfigureAwait(false);
                            }
                        }

                        this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(instanceId, previousOwned));
                        expectedETag = previousOwned.ETag;
                        previousOwned.MarkFenced();
                        await previousOwned.DisposeSessionAndTimersAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        previousOwned.FlushGate.Release();
                    }
                }
                finally
                {
                    previousOwned.TurnGate.Release();
                }
            }

            try
            {
                return await this.store.CreateAppendBlobAsync(
                    instanceBlobName,
                    initialMetadata,
                    expectedETag: expectedETag,
                    ifNoneMatch: false,
                    cancellationToken,
                    contentType: this.instanceBlobContentType).ConfigureAwait(false);
            }
            catch (BlobLeaseFencedException)
            {
                continue;
            }
        }
    }

    static bool IsSameParent(ParentInstanceInfo? left, ParentInstanceInfo? right)
        => left is not null
            && right is not null
            && left.TaskScheduledId == right.TaskScheduledId
            && string.Equals(left.OrchestrationInstance?.InstanceId, right.OrchestrationInstance?.InstanceId, StringComparison.Ordinal)
            && string.Equals(left.OrchestrationInstance?.ExecutionId, right.OrchestrationInstance?.ExecutionId, StringComparison.Ordinal);

    static bool ShouldDedupe(
        OrchestrationRuntimeStatus existingStatus,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses)
    {
        if (dedupeStatuses is not null)
        {
            return dedupeStatuses.Contains(existingStatus);
        }

        return !IsTerminal(existingStatus);
    }

    internal async Task RaiseEventCoreAsync(
        string instanceId,
        string eventName,
        string? serializedPayload,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        EventRaisedEvent raisedEvent = new(-1, this.UtcNow(), eventName, serializedPayload);
        await this.RouteControlMessageAsync(
            instanceId,
            targetExecutionId: null,
            MessageKinds.RaiseEvent,
            raisedEvent,
            requireMetadataSync: false,
            recursive: false,
            cancellationToken).ConfigureAwait(false);
    }

    internal Task TerminateInstanceCoreAsync(
        string instanceId,
        string? serializedOutput,
        bool recursive,
        CancellationToken cancellationToken)
        => this.TerminateInstanceCoreAsync(
            instanceId,
            serializedOutput,
            recursive,
            visited: new HashSet<string>(StringComparer.Ordinal),
            cancellationToken);

    async Task TerminateInstanceCoreAsync(
        string instanceId,
        string? serializedOutput,
        bool recursive,
        HashSet<string> visited,
        CancellationToken cancellationToken)
    {
        if (!visited.Add(instanceId))
        {
            return;
        }

        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyCollection<string>? childrenToTerminate = null;
        if (recursive)
        {
            childrenToTerminate = await this.GetChildInstanceIdsAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }

        ExecutionTerminatedEvent terminatedEvent = new(-1, this.UtcNow(), serializedOutput, recursive);
        await this.RouteControlMessageAsync(
            instanceId,
            targetExecutionId: null,
            MessageKinds.Terminate,
            terminatedEvent,
            requireMetadataSync: true,
            recursive,
            cancellationToken).ConfigureAwait(false);

        if (childrenToTerminate is { Count: > 0 })
        {
            foreach (string childId in childrenToTerminate)
            {
                await this.TerminateInstanceCoreAsync(childId, serializedOutput, recursive: true, visited, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    internal async Task SuspendInstanceCoreAsync(
        string instanceId,
        string? reason,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        ExecutionSuspendedEvent suspendedEvent = new(-1, this.UtcNow(), reason);
        await this.RouteControlMessageAsync(
            instanceId,
            targetExecutionId: null,
            MessageKinds.Suspend,
            suspendedEvent,
            requireMetadataSync: true,
            recursive: false,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task ResumeInstanceCoreAsync(
        string instanceId,
        string? reason,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        ExecutionResumedEvent resumedEvent = new(-1, this.UtcNow(), reason);
        await this.RouteControlMessageAsync(
            instanceId,
            targetExecutionId: null,
            MessageKinds.Resume,
            resumedEvent,
            requireMetadataSync: true,
            recursive: false,
            cancellationToken).ConfigureAwait(false);
    }

    async Task RouteControlMessageAsync(
        string instanceId,
        string? targetExecutionId,
        string kind,
        HistoryEvent historyEvent,
        bool requireMetadataSync,
        bool recursive,
        CancellationToken cancellationToken)
    {
        int partitionId = BlobNaming.GetPartitionId(instanceId, this.options.PartitionCount);
        if (this.TryGetOwnedReadyPartition(partitionId, out OwnedPartitionState partition))
        {
            await this.DeliverMessageToOwnedPartitionInstanceAsync(
                partition,
                instanceId,
                targetExecutionId,
                historyEvent,
                messageId: null,
                requireMetadataSync,
                recursive,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // Cross-worker or cold-client path (R12): timestamp-first filename preserves chronological Suspend/Resume ordering.
        DateTimeOffset now = this.UtcNow();
        string uniqueSuffix = Guid.NewGuid().ToString("N");
        string messageId = $"{now.UtcTicks:D19}-{kind}-{uniqueSuffix}";
        InboxMessagePayload payload = new(
            MessageId: messageId,
            Kind: kind,
            TargetInstanceId: instanceId,
            TargetExecutionId: targetExecutionId,
            Event: historyEvent,
            Recursive: recursive);

        ReadOnlyMemory<byte> inboxBytes = NdjsonHistoryLogSerializer.SerializeInboxMessage(payload);
        if (inboxBytes.Length > this.options.MaxHistoryBlobSizeBytes)
        {
            throw new ArgumentException(
                $"Serialized inbox command '{kind}' for instance '{instanceId}' ({inboxBytes.Length} bytes) " +
                $"exceeds MaxHistoryBlobSizeBytes ({this.options.MaxHistoryBlobSizeBytes} bytes).");
        }

        string controlInboxBlob = BlobNaming.InboxBlobName(partitionId, now, kind, uniqueSuffix);
        await this.store.UploadBlockBlobAsync(
            controlInboxBlob,
            inboxBytes,
            metadata: null,
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);
        this.TrackLocalUploadedInboxBlob(instanceId, controlInboxBlob);
    }

    async Task<bool> DeliverMessageToOwnedPartitionInstanceAsync(
        OwnedPartitionState partition,
        string instanceId,
        string? targetExecutionId,
        HistoryEvent historyEvent,
        string? messageId,
        bool requireMetadataSync,
        bool recursive,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? lockSetForStrayGrantBounce = null)
    {
        if (partition.IsFenced || this.UtcNow() >= partition.LeaseExpiresAtUtc)
        {
            throw new BlobLeaseFencedException($"Partition {partition.PartitionId} lease expired before delivering message to '{instanceId}'.");
        }

        if (!this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? state) || state.IsFenced)
        {
            // Fast-path check: never recover or mutate ETags for an already-terminal instance.
            BlobPropertiesData? existingProps = await this.store
                .GetPropertiesAsync(this.GetInstanceBlobName(instanceId), cancellationToken)
                .ConfigureAwait(false);
            if (existingProps is null
                || (BlobNaming.TryReadMetadataSummary(existingProps.Metadata, out InstanceMetadataSummary? existingSummary)
                    && (IsTerminal(existingSummary.Status) || this.IsLogicallyExpired(existingSummary))))
            {
                if (historyEvent is EntityLockGrantedEvent strayGrant && lockSetForStrayGrantBounce is { Count: > 0 })
                {
                    await this.BounceStrayEntityLockGrantAsync(
                        strayGrant.CriticalSectionId,
                        instanceId,
                        targetExecutionId,
                        lockSetForStrayGrantBounce,
                        cancellationToken).ConfigureAwait(false);
                }

                return true;
            }

            // Instance may be cold/unloaded in this partition; attempt to load it from storage.
            bool loaded = await this.RecoverSingleInstanceInPartitionAsync(partition, instanceId, cancellationToken)
                .ConfigureAwait(false);
            if (partition.IsFenced || this.UtcNow() >= partition.LeaseExpiresAtUtc)
            {
                throw new BlobLeaseFencedException($"Partition {partition.PartitionId} lease expired while recovering '{instanceId}'.");
            }

            if (!loaded || !this.activeInstances.TryGetValue(instanceId, out state) || state.IsFenced)
            {
                // T05: Verify the instance is genuinely terminal/absent before allowing an inbox message to be deleted.
                BlobPropertiesData? verifyProps = await this.store
                    .GetPropertiesAsync(this.GetInstanceBlobName(instanceId), cancellationToken)
                    .ConfigureAwait(false);
                if (verifyProps is not null
                    && (!BlobNaming.TryReadMetadataSummary(verifyProps.Metadata, out InstanceMetadataSummary? verifySummary)
                        || (!IsTerminal(verifySummary.Status) && !this.IsLogicallyExpired(verifySummary))))
                {
                    throw new BlobLeaseFencedException($"Instance '{instanceId}' could not be loaded on partition {partition.PartitionId}; deferring inbox delivery.");
                }

                if (historyEvent is EntityLockGrantedEvent strayGrant && lockSetForStrayGrantBounce is { Count: > 0 })
                {
                    await this.BounceStrayEntityLockGrantAsync(
                        strayGrant.CriticalSectionId,
                        instanceId,
                        targetExecutionId,
                        lockSetForStrayGrantBounce,
                        cancellationToken).ConfigureAwait(false);
                }

                return true;
            }
        }

        TaskCompletionSource commitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? inFlightDuplicateTask = null;
        bool shouldBounceStrayGrant = false;
        bool bufferedPreStart = false;
        bool shouldStartPreStartFlushLoop = false;
        bool awaitSpeculativeTerminal = false;
        lock (state.SyncRoot)
        {
            if (state.IsFenced)
            {
                throw new BlobLeaseFencedException($"Instance '{instanceId}' was fenced before message delivery.");
            }

            // U06 + H6: Validate targetExecutionId inside SyncRoot; bounce stray lock grants for superseded executions!
            if (!string.IsNullOrEmpty(targetExecutionId)
                && !string.Equals(state.ExecutionId, targetExecutionId, StringComparison.Ordinal))
            {
                if (historyEvent is EntityLockGrantedEvent && lockSetForStrayGrantBounce is { Count: > 0 })
                {
                    shouldBounceStrayGrant = true;
                }
                else
                {
                    return true;
                }
            }
            else if (IsTerminal(state.Status))
            {
                // T02: Never drop an inbox message on a speculative terminal status until terminal flush is durable!
                if (state.CompletedTcs.Task.IsCompletedSuccessfully)
                {
                    if (historyEvent is EntityLockGrantedEvent && lockSetForStrayGrantBounce is { Count: > 0 })
                    {
                        shouldBounceStrayGrant = true;
                    }
                    else
                    {
                        return true;
                    }
                }
                else
                {
                    awaitSpeculativeTerminal = true;
                }
            }
            else if (!string.IsNullOrEmpty(messageId) && state.ProcessedMessageIds.Contains(messageId))
            {
                return true;
            }
            else if (!string.IsNullOrEmpty(messageId) && state.InFlightMessageWaiters.TryGetValue(messageId, out TaskCompletionSource? existingInFlight))
            {
                // R3: Duplicate of an in-flight (not yet durably appended) message must join the original waiter!
                inFlightDuplicateTask = existingInFlight.Task;
            }
            else if (historyEvent is SubOrchestrationInstanceCompletedEvent sc && HasSubOrchestrationCompletion(state, sc.TaskScheduledId))
            {
                return true;
            }
            else if (historyEvent is SubOrchestrationInstanceFailedEvent sf && HasSubOrchestrationCompletion(state, sf.TaskScheduledId))
            {
                return true;
            }
            else if (historyEvent is EntityOperationCompletedEvent ec && HasEntityCallResponse(state, ec.RequestId))
            {
                return true;
            }
            else if (historyEvent is EntityOperationFailedEvent ef && HasEntityCallResponse(state, ef.RequestId))
            {
                return true;
            }
            else if (historyEvent is EntityLockGrantedEvent lg && HasEntityLockGranted(state, lg.CriticalSectionId))
            {
                return true;
            }
            else
            {
                if (!string.IsNullOrEmpty(messageId))
                {
                    state.InFlightMessageWaiters[messageId] = commitTcs;
                }

                PendingInboxItem item = new(historyEvent, commitTcs, requireMetadataSync, messageId);
                if (state.IsAwaitingScheduledStart)
                {
                    if (historyEvent is ExecutionTerminatedEvent && state.PendingScheduledStart is { } pendingStart)
                    {
                        state.IsAwaitingScheduledStart = false;
                        state.PendingScheduledStart = null;
                        state.CancelScheduledTimers();
                        state.Inbox.Enqueue(new PendingInboxItem(pendingStart));
                        foreach (PendingInboxItem buffered in state.PreStartBuffer)
                        {
                            state.Inbox.Enqueue(buffered);
                        }

                        state.PreStartBuffer.Clear();
                        state.Inbox.Enqueue(item);
                    }
                    else
                    {
                        // T08 & R3: Buffer the pre-start event AND enqueue its unprocessed-input flush atomically
                        // under SyncRoot; ProcessedMessageIds is updated only after AppendBytesAsync commits!
                        state.PreStartBuffer.Add(new PendingInboxItem(historyEvent, CommitTcs: null, requireMetadataSync, MessageId: null));

                        HistoryLogBatch preStartBatch = new([historyEvent], IsUnprocessedInput: true)
                        {
                            ProcessedMessageIds = !string.IsNullOrEmpty(messageId) ? [messageId] : null,
                        };
                        ReadOnlyMemory<byte> preStartBytes = this.serializer.Serialize(preStartBatch);
                        int preStartBlocks = Math.Max(1, (preStartBytes.Length + this.options.MaxAppendBlockSizeBytes - 1) / this.options.MaxAppendBlockSizeBytes);
                        PendingFlushRecord preStartFlush = new(
                            Batch: preStartBatch,
                            SerializedBytes: preStartBytes,
                            EstimatedBlocks: preStartBlocks,
                            Waiters: [commitTcs],
                            OutboxMessages: [],
                            StatusAfterTurn: OrchestrationRuntimeStatus.Pending,
                            RequireMetadataSync: false,
                            IsTerminal: false,
                            CommitTime: this.UtcNow());
                        shouldStartPreStartFlushLoop = EnqueuePendingFlushLocked(state, preStartFlush);
                        bufferedPreStart = true;
                    }
                }
                else
                {
                    state.Inbox.Enqueue(item);
                }
            }
        }

        if (shouldBounceStrayGrant && historyEvent is EntityLockGrantedEvent bouncedGrant && lockSetForStrayGrantBounce is { Count: > 0 })
        {
            await this.BounceStrayEntityLockGrantAsync(
                bouncedGrant.CriticalSectionId,
                instanceId,
                targetExecutionId,
                lockSetForStrayGrantBounce,
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (inFlightDuplicateTask is not null)
        {
            await inFlightDuplicateTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (awaitSpeculativeTerminal)
        {
            try
            {
                await state.CompletedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (historyEvent is EntityLockGrantedEvent termGrant && lockSetForStrayGrantBounce is { Count: > 0 })
                {
                    await this.BounceStrayEntityLockGrantAsync(
                        termGrant.CriticalSectionId,
                        instanceId,
                        targetExecutionId,
                        lockSetForStrayGrantBounce,
                        cancellationToken).ConfigureAwait(false);
                }

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new BlobLeaseFencedException($"Instance '{instanceId}' did not durably finalize; retry message delivery.", ex);
            }
        }

        if (bufferedPreStart)
        {
            if (shouldStartPreStartFlushLoop)
            {
                _ = Task.Run(() => this.DrainInstanceFlushesAsync(state), CancellationToken.None);
            }

            await commitTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        this.TriggerTurnLoop(state);
        await commitTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

        if (recursive && historyEvent is ExecutionTerminatedEvent termEv)
        {
            IReadOnlyCollection<string> children = await this.GetChildInstanceIdsAsync(instanceId, cancellationToken)
                .ConfigureAwait(false);
            foreach (string childId in children)
            {
                await this.TerminateInstanceCoreAsync(childId, termEv.Input, recursive: true, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return true;
    }

    async Task BounceStrayEntityLockGrantAsync(
        string criticalSectionId,
        string ownerInstanceId,
        string? ownerExecutionId,
        IReadOnlyList<string> lockSet,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = this.UtcNow();
        foreach (string targetEntityStr in lockSet)
        {
            EntityUnlockSentEvent unlockEv = new(
                EventId: -1,
                Timestamp: now,
                CriticalSectionId: criticalSectionId,
                ParentInstanceId: ownerInstanceId,
                TargetInstanceId: targetEntityStr)
            {
                ParentExecutionId = ownerExecutionId,
            };
            OutboxMessageRecord unlockMsg = new(
                MessageId: $"bounce-{criticalSectionId}-{Guid.NewGuid():N}",
                Kind: MessageKinds.EntityUnlock,
                TargetInstanceId: targetEntityStr,
                Event: unlockEv);
            await this.DeliverOutboxMessageAsync(unlockMsg, cancellationToken, allowLocalFastPath: false)
                .ConfigureAwait(false);
        }
    }

    internal async Task<OrchestrationMetadata?> GetInstanceCoreAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? ownedState) && !ownedState.IsFenced)
        {
            return ownedState.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
        }

        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        string instanceBlobName = this.GetInstanceBlobName(instanceId);

        if (!includeInputsAndOutputs)
        {
            BlobPropertiesData? props = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (props is null
                || !BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? summary)
                || this.IsLogicallyExpired(summary))
            {
                return null;
            }

            // U17: If oversized tags were omitted from blob metadata, read full blob history so tags are not lost.
            if (props.Metadata.ContainsKey("tagstrunc"))
            {
                OrchestrationMetadata? full = await this.ReadFullOrchestrationMetadataFromBlobAsync(
                    instanceId,
                    instanceBlobName,
                    dataConverter,
                    cancellationToken).ConfigureAwait(false);
                if (full is not null)
                {
                    return new OrchestrationMetadata(full.Name, full.InstanceId)
                    {
                        RuntimeStatus = full.RuntimeStatus,
                        CreatedAt = full.CreatedAt,
                        LastUpdatedAt = full.LastUpdatedAt,
                        Tags = full.Tags,
                    };
                }
            }

            // U16: A 0-byte append blob has not yet committed Turn 1; report Pending to cold readers until Turn 1 appends.
            if (summary.Status == OrchestrationRuntimeStatus.Running && props.ContentLength == 0)
            {
                summary = summary with { Status = OrchestrationRuntimeStatus.Pending };
            }

            return summary.ToOrchestrationMetadata();
        }

        return await this.ReadFullOrchestrationMetadataFromBlobAsync(
            instanceId,
            instanceBlobName,
            dataConverter,
            cancellationToken).ConfigureAwait(false);
    }

    async Task<OrchestrationMetadata?> ReadFullOrchestrationMetadataFromBlobAsync(
        string instanceId,
        string instanceBlobName,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        BlobDownloadData? download = await this.store
            .DownloadAsync(instanceBlobName, this.options.MaxHistoryBlobSizeBytes, cancellationToken)
            .ConfigureAwait(false);
        if (download is null)
        {
            return null;
        }

        BlobNaming.TryReadMetadataSummary(download.Metadata, out InstanceMetadataSummary? summary);
        if (this.IsLogicallyExpired(summary))
        {
            return null;
        }

        IReadOnlyList<HistoryLogBatch> batches = this.serializer.Deserialize(download.Content, out _);
        ReconstructedLogState state = ReconstructFromBatches(batches);

        ExecutionStartedEvent? started = state.ExecutionStarted;
        if (started is null && summary is not null && !string.IsNullOrEmpty(summary.ExecutionId))
        {
            // Pending instance whose Turn 1 has not committed yet: check active/pNNN/{id}/{execId} for serialized input.
            int partId = BlobNaming.GetPartitionId(instanceId, this.options.PartitionCount);
            BlobDownloadData? activeBlob = await this.store.DownloadAsync(
                BlobNaming.ActiveBlobName(partId, instanceId, summary.ExecutionId),
                this.options.MaxHistoryBlobSizeBytes,
                cancellationToken).ConfigureAwait(false);
            ActiveMarkerPayload? activePayload = activeBlob is not null
                ? NdjsonHistoryLogSerializer.DeserializeActiveMarker(activeBlob.Content)
                : null;
            started = activePayload?.PendingStart;
        }

        string name = started?.Name ?? summary?.Name ?? string.Empty;
        // V11: Report Pending for a 0-byte blob with no committed history even if metadata optimistically says Running.
        OrchestrationRuntimeStatus fallbackStatus = summary?.Status == OrchestrationRuntimeStatus.Running && state.CommittedEvents.Count == 0
            ? OrchestrationRuntimeStatus.Pending
            : summary?.Status ?? OrchestrationRuntimeStatus.Pending;
        OrchestrationRuntimeStatus status = state.ExecutionCompleted?.OrchestrationStatus
            ?? (state.IsSuspended ? OrchestrationRuntimeStatus.Suspended : (started is not null && state.CommittedEvents.Count > 0 ? OrchestrationRuntimeStatus.Running : fallbackStatus));
        DateTimeOffset createdAt = summary?.CreatedAt ?? started?.Timestamp ?? default;
        DateTimeOffset lastUpdatedAt = state.ExecutionCompleted?.Timestamp
            ?? (state.CommittedEvents.Count > 0 ? state.CommittedEvents[^1].Timestamp : summary?.LastUpdatedAt ?? createdAt);
        IReadOnlyDictionary<string, string> tags = started?.Tags is { Count: > 0 }
            ? started.Tags
            : summary?.Tags ?? new Dictionary<string, string>();

        return new OrchestrationMetadata(name, instanceId)
        {
            RuntimeStatus = status,
            CreatedAt = createdAt,
            LastUpdatedAt = lastUpdatedAt,
            Tags = tags,
            DataConverter = dataConverter,
            SerializedInput = started?.Input,
            SerializedOutput = state.ExecutionCompleted?.Result,
            SerializedCustomStatus = state.CustomStatus,
            FailureDetails = state.ExecutionCompleted?.FailureDetails,
        };
    }

    internal async Task<Page<OrchestrationMetadata>> QueryInstancesPageCoreAsync(
        OrchestrationQuery? filter,
        string? continuationToken,
        int pageSize,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        bool includeIo = filter?.FetchInputsAndOutputs ?? false;
        HashSet<OrchestrationRuntimeStatus>? statuses = filter?.Statuses is not null
            ? [.. filter.Statuses]
            : null;

        string prefix = !string.IsNullOrEmpty(filter?.InstanceIdPrefix)
            ? BlobNaming.InstancePrefixFilter(filter.InstanceIdPrefix)
            : BlobNaming.InstancesPrefix;

        List<OrchestrationMetadata> results = new(pageSize);
        string? currentToken = continuationToken;

        // Loop across storage pages only while the current filtered page is still empty and more storage pages exist.
        while (true)
        {
            BlobListPageData blobPage = await this.store
                .ListBlobsPageAsync(prefix, includeMetadata: true, currentToken, pageSize, cancellationToken)
                .ConfigureAwait(false);

            foreach (BlobListItemData item in blobPage.Items)
            {
                if (!BlobNaming.TryReadMetadataSummary(item.Metadata, out InstanceMetadataSummary? summary))
                {
                    continue;
                }

                OrchestrationMetadata? liveOverlay = null;
                if (this.activeInstances.TryGetValue(summary.InstanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
                {
                    liveOverlay = owned.ToOrchestrationMetadata(includeIo, dataConverter);
                }

                if (liveOverlay is null && this.IsLogicallyExpired(summary))
                {
                    continue;
                }

                string effectiveId = liveOverlay?.InstanceId ?? summary.InstanceId;
                OrchestrationRuntimeStatus effectiveStatus = liveOverlay?.RuntimeStatus ?? summary.Status;
                DateTimeOffset effectiveCreatedAt = liveOverlay?.CreatedAt ?? summary.CreatedAt;

                if (!string.IsNullOrEmpty(filter?.InstanceIdPrefix)
                    && !effectiveId.StartsWith(filter.InstanceIdPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (filter?.CreatedFrom is { } from && effectiveCreatedAt < from)
                {
                    continue;
                }

                if (filter?.CreatedTo is { } to && effectiveCreatedAt > to)
                {
                    continue;
                }

                if (statuses is not null && !statuses.Contains(effectiveStatus))
                {
                    continue;
                }

                if (liveOverlay is not null)
                {
                    results.Add(liveOverlay);
                }
                else if (!includeIo && !item.Metadata.ContainsKey("tagstrunc"))
                {
                    results.Add(summary.ToOrchestrationMetadata());
                }
                else
                {
                    OrchestrationMetadata? full = await this.ReadFullOrchestrationMetadataFromBlobAsync(
                        summary.InstanceId,
                        item.Name,
                        dataConverter,
                        cancellationToken).ConfigureAwait(false);
                    if (full is not null)
                    {
                        // W11: Re-check status filter against authoritative full history status before returning.
                        if (statuses is not null && !statuses.Contains(full.RuntimeStatus))
                        {
                            continue;
                        }

                        results.Add(includeIo
                            ? full
                            : new OrchestrationMetadata(full.Name, full.InstanceId)
                            {
                                RuntimeStatus = full.RuntimeStatus,
                                CreatedAt = full.CreatedAt,
                                LastUpdatedAt = full.LastUpdatedAt,
                                Tags = full.Tags,
                            });
                    }
                }
            }

            currentToken = blobPage.ContinuationToken;
            if (results.Count > 0 || string.IsNullOrEmpty(currentToken))
            {
                return new Page<OrchestrationMetadata>(results, currentToken);
            }
        }
    }

    internal async Task<IReadOnlyList<OrchestrationMetadata>> QueryInstancesCoreAsync(
        OrchestrationQuery? filter,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        bool includeIo = filter?.FetchInputsAndOutputs ?? false;
        HashSet<OrchestrationRuntimeStatus>? statuses = filter?.Statuses is not null
            ? [.. filter.Statuses]
            : null;

        string prefix = !string.IsNullOrEmpty(filter?.InstanceIdPrefix)
            ? BlobNaming.InstancePrefixFilter(filter.InstanceIdPrefix)
            : BlobNaming.InstancesPrefix;

        List<OrchestrationMetadata> results = [];

        await foreach (BlobListItemData item in this.store
            .ListBlobsAsync(prefix, includeMetadata: true, cancellationToken)
            .ConfigureAwait(false))
        {
            if (!BlobNaming.TryReadMetadataSummary(item.Metadata, out InstanceMetadataSummary? summary))
            {
                continue;
            }

            // Overlay authoritative live state if this process owns the active lease (for example,
            // while an async Pending -> Running metadata update is still in flight).
            OrchestrationMetadata? liveOverlay = null;
            if (this.activeInstances.TryGetValue(summary.InstanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
            {
                liveOverlay = owned.ToOrchestrationMetadata(includeIo, dataConverter);
            }

            if (liveOverlay is null && this.IsLogicallyExpired(summary))
            {
                continue;
            }

            string effectiveId = liveOverlay?.InstanceId ?? summary.InstanceId;
            OrchestrationRuntimeStatus effectiveStatus = liveOverlay?.RuntimeStatus ?? summary.Status;
            DateTimeOffset effectiveCreatedAt = liveOverlay?.CreatedAt ?? summary.CreatedAt;

            if (!string.IsNullOrEmpty(filter?.InstanceIdPrefix)
                && !effectiveId.StartsWith(filter.InstanceIdPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (filter?.CreatedFrom is { } from && effectiveCreatedAt < from)
            {
                continue;
            }

            if (filter?.CreatedTo is { } to && effectiveCreatedAt > to)
            {
                continue;
            }

            if (statuses is not null && !statuses.Contains(effectiveStatus))
            {
                continue;
            }

            if (liveOverlay is not null)
            {
                results.Add(liveOverlay);
            }
            else if (!includeIo && !item.Metadata.ContainsKey("tagstrunc"))
            {
                results.Add(summary.ToOrchestrationMetadata());
            }
            else
            {
                OrchestrationMetadata? full = await this.ReadFullOrchestrationMetadataFromBlobAsync(
                    summary.InstanceId,
                    item.Name,
                    dataConverter,
                    cancellationToken).ConfigureAwait(false);
                if (full is not null)
                {
                    // W11: Re-check status filter against authoritative full history status before returning.
                    if (statuses is not null && !statuses.Contains(full.RuntimeStatus))
                    {
                        continue;
                    }

                    results.Add(includeIo
                        ? full
                        : new OrchestrationMetadata(full.Name, full.InstanceId)
                        {
                            RuntimeStatus = full.RuntimeStatus,
                            CreatedAt = full.CreatedAt,
                            LastUpdatedAt = full.LastUpdatedAt,
                            Tags = full.Tags,
                        });
                }
            }
        }

        return results;
    }

    internal async Task<IReadOnlyList<HistoryEvent>> GetHistoryCoreAsync(
        string instanceId,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced && !owned.IsEvicted)
        {
            await owned.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!owned.IsFenced && !owned.IsEvicted)
                {
                    // U16: Return only the durably committed prefix of owned.History (never speculative uncommitted turns).
                    int committedCount;
                    lock (owned.SyncRoot)
                    {
                        committedCount = Math.Min(owned.CommittedHistoryCount, owned.History.Count);
                    }

                    return owned.History.GetRange(0, committedCount);
                }
            }
            finally
            {
                owned.TurnGate.Release();
            }
        }

        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);
        BlobDownloadData? download = await this.store
            .DownloadAsync(this.GetInstanceBlobName(instanceId), this.options.MaxHistoryBlobSizeBytes, cancellationToken)
            .ConfigureAwait(false);

        if (download is null
            || (BlobNaming.TryReadMetadataSummary(download.Metadata, out InstanceMetadataSummary? historySummary)
                && this.IsLogicallyExpired(historySummary)))
        {
            throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
        }

        IReadOnlyList<HistoryLogBatch> batches = this.serializer.Deserialize(download.Content, out _);
        return ReconstructFromBatches(batches).CommittedEvents;
    }

    internal async Task<OrchestrationMetadata> WaitForInstanceStartCoreAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
            {
                if (owned.CommittedStatus != OrchestrationRuntimeStatus.Pending)
                {
                    return owned.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
                }

                try
                {
                    await owned.StartedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (!owned.IsFenced && owned.CommittedStatus != OrchestrationRuntimeStatus.Pending)
                    {
                        return owned.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
                    }
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Instance was fenced or moved; fall through to storage polling.
                }
            }

            OrchestrationMetadata? metadata = await this.GetInstanceCoreAsync(
                instanceId,
                includeInputsAndOutputs,
                dataConverter,
                cancellationToken).ConfigureAwait(false);

            if (metadata is not null && metadata.RuntimeStatus != OrchestrationRuntimeStatus.Pending)
            {
                return metadata;
            }

            await Task.Delay(this.options.WaitPollingInterval, this.options.TimeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal async Task<OrchestrationMetadata> WaitForInstanceCompletionCoreAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
            {
                // T02: Always await CompletedTcs (never shortcut on speculative owned.Status) so callers
                // NEVER observe terminal completion before the terminal append and finalization are durable!
                try
                {
                    await owned.CompletedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (IsTerminal(owned.CommittedStatus))
                    {
                        return owned.ToOrchestrationMetadata(includeInputsAndOutputs, dataConverter);
                    }
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Instance was fenced (for example, rolling restart); fall through to storage polling.
                }
            }

            // Poll lightweight blob metadata first to avoid downloading the entire append blob on every poll tick.
            OrchestrationMetadata? metadata = await this.GetInstanceCoreAsync(
                instanceId,
                includeInputsAndOutputs: false,
                dataConverter,
                cancellationToken).ConfigureAwait(false);

            if (metadata is not null && metadata.IsCompleted)
            {
                if (!includeInputsAndOutputs)
                {
                    return metadata;
                }

                OrchestrationMetadata? full = await this.GetInstanceCoreAsync(
                    instanceId,
                    includeInputsAndOutputs: true,
                    dataConverter,
                    cancellationToken).ConfigureAwait(false);
                if (full is not null)
                {
                    return full;
                }

                return metadata;
            }

            await Task.Delay(this.options.WaitPollingInterval, this.options.TimeProvider, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    internal async Task<string> RestartInstanceCoreAsync(
        string instanceId,
        bool restartWithNewInstanceId,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        string name;
        string version;
        string? input;
        IReadOnlyDictionary<string, string>? tags;
        OrchestrationRuntimeStatus status;

        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
        {
            name = owned.Name;
            version = owned.Version;
            input = owned.SerializedInput;
            tags = owned.Tags;
            status = owned.CommittedStatus;
        }
        else
        {
            BlobDownloadData? download = await this.store
                .DownloadAsync(this.GetInstanceBlobName(instanceId), this.options.MaxHistoryBlobSizeBytes, cancellationToken)
                .ConfigureAwait(false);
            if (download is null)
            {
                throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
            }

            BlobNaming.TryReadMetadataSummary(download.Metadata, out InstanceMetadataSummary? summary);
            if (this.IsLogicallyExpired(summary))
            {
                throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
            }
            ReconstructedLogState state = ReconstructFromBatches(this.serializer.Deserialize(download.Content, out _));
            ExecutionStartedEvent? started = state.ExecutionStarted;

            if (started is null && summary is not null && !string.IsNullOrEmpty(summary.ExecutionId))
            {
                int partId = BlobNaming.GetPartitionId(instanceId, this.options.PartitionCount);
                BlobDownloadData? activeBlob = await this.store
                    .DownloadAsync(BlobNaming.ActiveBlobName(partId, instanceId, summary.ExecutionId), this.options.MaxHistoryBlobSizeBytes, cancellationToken)
                    .ConfigureAwait(false);
                started = activeBlob is not null
                    ? NdjsonHistoryLogSerializer.DeserializeActiveMarker(activeBlob.Content)?.PendingStart
                    : null;
            }

            name = started?.Name ?? summary?.Name ?? string.Empty;
            version = started?.Version ?? summary?.Version ?? string.Empty;
            input = started?.Input;
            tags = started?.Tags ?? summary?.Tags;
            status = state.ExecutionCompleted?.OrchestrationStatus
                ?? summary?.Status
                ?? OrchestrationRuntimeStatus.Running;
        }

        if (!restartWithNewInstanceId && !IsTerminal(status))
        {
            throw new InvalidOperationException($"An orchestration with the instanceId {instanceId} cannot be restarted.");
        }

        string targetId = restartWithNewInstanceId ? Guid.NewGuid().ToString("N") : instanceId;
        return await this.CreateOrchestrationCoreAsync(
            name,
            version,
            targetId,
            input,
            tags,
            scheduledStartTime: null,
            dedupeStatuses: null,
            parentInstance: null,
            parentTraceContext: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal Task<PurgeResult> PurgeInstanceCoreAsync(
        string instanceId,
        bool recursive,
        CancellationToken cancellationToken)
        => this.PurgeInstanceCoreAsync(
            instanceId,
            recursive,
            visited: new HashSet<string>(StringComparer.Ordinal),
            cancellationToken);

    async Task<PurgeResult> PurgeInstanceCoreAsync(
        string instanceId,
        bool recursive,
        HashSet<string> visited,
        CancellationToken cancellationToken)
    {
        if (!visited.Add(instanceId))
        {
            return new PurgeResult(0, isComplete: true);
        }

        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned)
            && !owned.IsFenced
            && !owned.IsTerminalFinalized)
        {
            return new PurgeResult(0, isComplete: true);
        }

        string instanceBlobName = this.GetInstanceBlobName(instanceId);
        BlobPropertiesData? props = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
            .ConfigureAwait(false);
        if (props is null)
        {
            return new PurgeResult(0, isComplete: true);
        }

        if (BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? summary)
            && !IsTerminal(summary.Status))
        {
            return new PurgeResult(0, isComplete: true);
        }

        IReadOnlyCollection<string>? children = null;
        if (recursive)
        {
            children = await this.GetChildInstanceIdsAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }

        bool deleted;
        try
        {
            deleted = await this.store
                .DeleteBlobIfExistsAsync(instanceBlobName, leaseId: null, expectedETag: props.ETag, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (BlobLeaseFencedException)
        {
            // Instance was modified concurrently (for example, recreated).
            return new PurgeResult(0, isComplete: true);
        }

        if (deleted)
        {
            string? purgedExecId = null;
            if (BlobNaming.TryReadMetadataSummary(props.Metadata, out InstanceMetadataSummary? purgedSummary)
                && !string.IsNullOrEmpty(purgedSummary.ExecutionId))
            {
                purgedExecId = purgedSummary.ExecutionId;
                int partId = BlobNaming.GetPartitionId(instanceId, this.options.PartitionCount);
                await this.store
                    .DeleteBlobIfExistsAsync(
                        BlobNaming.ActiveBlobName(partId, instanceId, purgedExecId),
                        leaseId: null,
                        expectedETag: null,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            // V04: Only remove from activeInstances if the current entry matches the purged execution (never evict a newly recreated execution!).
            if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? currentOwned)
                && (string.IsNullOrEmpty(purgedExecId)
                    || string.Equals(currentOwned.ExecutionId, purgedExecId, StringComparison.Ordinal)))
            {
                this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(instanceId, currentOwned));
            }
        }

        int count = deleted ? 1 : 0;
        if (children is { Count: > 0 })
        {
            foreach (string childId in children)
            {
                PurgeResult childResult = await this.PurgeInstanceCoreAsync(childId, recursive: true, visited, cancellationToken)
                    .ConfigureAwait(false);
                count += childResult.PurgedInstanceCount;
            }
        }

        return new PurgeResult(count, isComplete: true);
    }

    internal async Task<PurgeResult> PurgeAllInstancesCoreAsync(
        PurgeInstancesFilter filter,
        bool recursive,
        CancellationToken cancellationToken)
    {
        await this.EnsureContainerExistsAsync(cancellationToken).ConfigureAwait(false);

        HashSet<OrchestrationRuntimeStatus>? statuses = filter.Statuses is not null
            ? [.. filter.Statuses]
            : null;
        List<string> toPurge = [];

        await foreach (BlobListItemData item in this.store
            .ListBlobsAsync(BlobNaming.InstancesPrefix, includeMetadata: true, cancellationToken)
            .ConfigureAwait(false))
        {
            if (!BlobNaming.TryReadMetadataSummary(item.Metadata, out InstanceMetadataSummary? summary))
            {
                continue;
            }

            if (!IsTerminal(summary.Status))
            {
                continue;
            }

            if (filter.CreatedFrom is { } from && summary.CreatedAt < from)
            {
                continue;
            }

            if (filter.CreatedTo is { } to && summary.CreatedAt > to)
            {
                continue;
            }

            if (statuses is not null && !statuses.Contains(summary.Status))
            {
                continue;
            }

            toPurge.Add(summary.InstanceId);
        }

        int total = 0;
        foreach (string id in toPurge)
        {
            PurgeResult result = await this.PurgeInstanceCoreAsync(id, recursive, cancellationToken)
                .ConfigureAwait(false);
            total += result.PurgedInstanceCount;
        }

        return new PurgeResult(total, isComplete: true);
    }

    async Task<IReadOnlyCollection<string>> GetChildInstanceIdsAsync(
        string instanceId,
        CancellationToken cancellationToken)
    {
        if (this.activeInstances.TryGetValue(instanceId, out ActiveInstanceState? owned) && !owned.IsFenced)
        {
            lock (owned.SyncRoot)
            {
                return [.. owned.ChildInstanceIds];
            }
        }

        BlobDownloadData? download = await this.store
            .DownloadAsync(this.GetInstanceBlobName(instanceId), this.options.MaxHistoryBlobSizeBytes, cancellationToken)
            .ConfigureAwait(false);
        if (download is null)
        {
            return [];
        }

        ReconstructedLogState reconstructed = ReconstructFromBatches(this.serializer.Deserialize(download.Content, out _));
        return [.. reconstructed.ChildInstanceIds];
    }
}
