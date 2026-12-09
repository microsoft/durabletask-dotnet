// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    const string FireAndForgetTag = "orchestration:fire-and-forget";

    async Task RecoverActiveInstancesAsync(CancellationToken cancellationToken)
    {
        List<string> activeInstanceIds = [];
        await foreach (BlobListItemData item in this.store
            .ListBlobsAsync(BlobNaming.ActivePrefix, includeMetadata: false, cancellationToken)
            .ConfigureAwait(false))
        {
            string instanceId = BlobNaming.DecodeInstanceIdFromBlobName(item.Name, BlobNaming.ActivePrefix);
            if (!string.IsNullOrEmpty(instanceId))
            {
                activeInstanceIds.Add(instanceId);
            }
        }

        if (activeInstanceIds.Count == 0)
        {
            return;
        }

        this.logger.LogInformation(
            "Found {Count} active orchestration marker(s) in container '{Container}' for startup recovery.",
            activeInstanceIds.Count,
            this.options.ContainerName);

        foreach (string instanceId in activeInstanceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await this.RecoverSingleInstanceAsync(instanceId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Error recovering orchestration instance '{InstanceId}'. Scheduling retry.", instanceId);
                this.pendingRecoveryRetries[instanceId] = 0;
            }
        }
    }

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

            if (this.pendingRecoveryRetries.IsEmpty)
            {
                continue;
            }

            foreach (string instanceId in this.pendingRecoveryRetries.Keys.ToArray())
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    bool resolved = await this.RecoverSingleInstanceAsync(instanceId, stoppingToken)
                        .ConfigureAwait(false);
                    if (resolved)
                    {
                        this.pendingRecoveryRetries.TryRemove(instanceId, out _);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    this.logger.LogDebug(
                        ex,
                        "Retry recovery failed for orchestration instance '{InstanceId}'; will retry.",
                        instanceId);
                }
            }
        }
    }

    /// <summary>
    /// Attempts to acquire the per-instance lease and recover a single orchestration instance from its append blob
    /// and <c>active/{id}</c> marker. Returns <c>true</c> if the instance was recovered or no longer needs recovery,
    /// or <c>false</c> if the blob is currently leased by another process (rolling restart) and should be retried.
    /// </summary>
    internal async Task<bool> RecoverSingleInstanceAsync(string instanceId, CancellationToken cancellationToken)
    {
        if (this.activeInstances.ContainsKey(instanceId))
        {
            return true;
        }

        WorkerRuntimeContext? runtime = Volatile.Read(ref this.workerContext);
        if (runtime is null)
        {
            return false;
        }

        string instanceBlobName = BlobNaming.InstanceBlobName(instanceId);
        string activeBlobName = BlobNaming.ActiveBlobName(instanceId);

        string? leaseId = await this.store
            .TryAcquireLeaseAsync(instanceBlobName, this.options.LeaseDuration, proposedLeaseId: null, cancellationToken)
            .ConfigureAwait(false);

        if (leaseId is null)
        {
            BlobPropertiesData? props = await this.store.GetPropertiesAsync(instanceBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (props is null)
            {
                // Orphan active marker whose instance blob no longer exists.
                await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            // Still leased by another process (for example, old replica during a rolling restart).
            this.pendingRecoveryRetries[instanceId] = 0;
            return false;
        }

        bool leaseTransferred = false;
        try
        {
            Task<BlobDownloadData?> instanceDownloadTask = this.store.DownloadAsync(instanceBlobName, cancellationToken);
            Task<BlobDownloadData?> activeDownloadTask = this.store.DownloadAsync(activeBlobName, cancellationToken);
            await Task.WhenAll(instanceDownloadTask, activeDownloadTask).ConfigureAwait(false);

            BlobDownloadData? instanceBlob = instanceDownloadTask.Result;
            BlobDownloadData? activeBlob = activeDownloadTask.Result;

            if (instanceBlob is null)
            {
                await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            ActiveMarkerPayload? activePayload = activeBlob is not null
                ? NdjsonHistoryLogSerializer.DeserializeActiveMarker(activeBlob.Content)
                : null;

            long appendOffset = instanceBlob.ContentLength;
            IReadOnlyList<HistoryLogBatch> batches = this.serializer.Deserialize(instanceBlob.Content, out bool hasTruncatedTail);

            if (hasTruncatedTail)
            {
                ReadOnlyMemory<byte> recoveryMarker = this.serializer.GetTruncatedTailRecoveryMarker();
                if (!recoveryMarker.IsEmpty)
                {
                    appendOffset = await this.store.AppendBytesAsync(
                        instanceBlobName,
                        recoveryMarker,
                        leaseId,
                        appendOffset,
                        this.options.MaxAppendBlockSizeBytes,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            ReconstructedLogState reconstructed = ReconstructFromBatches(batches);
            BlobNaming.TryReadMetadataSummary(instanceBlob.Metadata, out InstanceMetadataSummary? metadataSummary);

            // Case 1: Crashed mid-ContinueAsNew between writing active/{id} seed and finishing reset/Turn 1.
            if (activePayload is { IsContinueAsNewSeed: true, PendingStart: { } canStart }
                && !string.Equals(
                    activePayload.ExecutionId,
                    reconstructed.ExecutionStarted?.OrchestrationInstance?.ExecutionId,
                    StringComparison.Ordinal))
            {
                DateTimeOffset now = this.UtcNow();
                DateTimeOffset createdAt = metadataSummary?.CreatedAt ?? canStart.Timestamp;

                if (appendOffset > 0)
                {
                    Dictionary<string, string> resetMeta = BlobNaming.CreateBlobMetadata(
                        instanceId,
                        canStart.Name,
                        canStart.Version,
                        activePayload.ExecutionId,
                        OrchestrationRuntimeStatus.Running,
                        createdAt,
                        now,
                        canStart.Tags);

                    await this.store.CreateAppendBlobAsync(
                        instanceBlobName,
                        resetMeta,
                        leaseId,
                        ifNoneMatch: false,
                        cancellationToken).ConfigureAwait(false);
                    appendOffset = 0;
                }

                ActiveInstanceState canState = new(
                    instanceId,
                    canStart.Name,
                    canStart.Version ?? string.Empty,
                    activePayload.ExecutionId,
                    canStart.Input,
                    canStart.Tags,
                    canStart.ParentInstance,
                    createdAt,
                    now,
                    OrchestrationRuntimeStatus.Running,
                    leaseId,
                    appendOffset);

                if (this.activeInstances.TryAdd(instanceId, canState))
                {
                    leaseTransferred = true;
                    this.StartLeaseRenewal(canState);
                    lock (canState.SyncRoot)
                    {
                        canState.Inbox.Enqueue(new PendingInboxItem(canStart));
                        if (activePayload.CarryoverEvents is not null)
                        {
                            foreach (HistoryEvent ev in activePayload.CarryoverEvents)
                            {
                                canState.Inbox.Enqueue(new PendingInboxItem(ev));
                            }
                        }

                        foreach (HistoryEvent ev in reconstructed.TrailingUnprocessedInputs)
                        {
                            canState.Inbox.Enqueue(new PendingInboxItem(ev));
                        }
                    }

                    this.TriggerTurnLoop(canState);
                }

                return true;
            }

            // Case 2: Empty committed history (Pending start, future StartAt, or crash before Turn 1 committed).
            if (reconstructed.CommittedEvents.Count == 0)
            {
                if (activePayload?.PendingStart is not { } pendingStart)
                {
                    await this.store.DeleteBlobIfExistsAsync(activeBlobName, leaseId: null, cancellationToken)
                        .ConfigureAwait(false);
                    return true;
                }

                string execId = pendingStart.OrchestrationInstance?.ExecutionId
                    ?? (string.IsNullOrEmpty(activePayload.ExecutionId) ? Guid.NewGuid().ToString("N") : activePayload.ExecutionId);
                DateTimeOffset createdAt = metadataSummary?.CreatedAt ?? pendingStart.Timestamp;

                ActiveInstanceState pendingState = new(
                    instanceId,
                    pendingStart.Name,
                    pendingStart.Version ?? string.Empty,
                    execId,
                    pendingStart.Input,
                    pendingStart.Tags,
                    pendingStart.ParentInstance,
                    createdAt,
                    createdAt,
                    OrchestrationRuntimeStatus.Pending,
                    leaseId,
                    appendOffset);

                if (!this.activeInstances.TryAdd(instanceId, pendingState))
                {
                    return true;
                }

                leaseTransferred = true;
                this.StartLeaseRenewal(pendingState);

                if (pendingStart.ScheduledStartTimestamp is { } startAt && startAt > this.UtcNow())
                {
                    this.ScheduleDelayedStart(
                        pendingState,
                        execId,
                        startAt,
                        pendingStart,
                        activePayload.CarryoverEvents,
                        reconstructed.TrailingUnprocessedInputs);
                }
                else
                {
                    lock (pendingState.SyncRoot)
                    {
                        pendingState.Inbox.Enqueue(new PendingInboxItem(pendingStart));
                        if (activePayload.CarryoverEvents is not null)
                        {
                            foreach (HistoryEvent ev in activePayload.CarryoverEvents)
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

            ExecutionStartedEvent startedEvent = reconstructed.ExecutionStarted
                ?? throw new InvalidDataException($"Committed history for '{instanceId}' is missing ExecutionStartedEvent.");

            string recoveredExecutionId = startedEvent.OrchestrationInstance?.ExecutionId
                ?? metadataSummary?.ExecutionId
                ?? string.Empty;
            DateTimeOffset recoveredCreatedAt = metadataSummary?.CreatedAt ?? startedEvent.Timestamp;
            DateTimeOffset recoveredLastUpdated = reconstructed.CommittedEvents[^1].Timestamp;

            // Case 3: Committed history is already terminal (crashed after AppendBlockAsync, before finalizing).
            if (reconstructed.ExecutionCompleted is { } completedEvent)
            {
                ActiveInstanceState terminalState = new(
                    instanceId,
                    startedEvent.Name,
                    startedEvent.Version ?? string.Empty,
                    recoveredExecutionId,
                    startedEvent.Input,
                    startedEvent.Tags,
                    startedEvent.ParentInstance,
                    recoveredCreatedAt,
                    completedEvent.Timestamp,
                    completedEvent.OrchestrationStatus,
                    leaseId,
                    appendOffset)
                {
                    SerializedOutput = completedEvent.Result,
                    SerializedCustomStatus = reconstructed.CustomStatus,
                    FailureDetails = completedEvent.FailureDetails,
                };

                leaseTransferred = true;
                await this.FinalizeTerminalInstanceLockedAsync(terminalState, leaseId, cancellationToken)
                    .ConfigureAwait(false);

                if (startedEvent.ParentInstance is { OrchestrationInstance: { } parentInst } parent)
                {
                    _ = Task.Run(
                        () => this.DeliverSubOrchestrationCompletionAsync(
                        parentInst.InstanceId,
                        parentInst.ExecutionId,
                        parent.TaskScheduledId,
                        completedEvent.OrchestrationStatus,
                        completedEvent.Result,
                            completedEvent.FailureDetails),
                        CancellationToken.None);
                }

                return true;
            }

            // Case 4: Non-terminal active orchestration (Running or Suspended).
            OrchestrationRuntimeStatus recoveredStatus = reconstructed.IsSuspended
                ? OrchestrationRuntimeStatus.Suspended
                : OrchestrationRuntimeStatus.Running;

            ActiveInstanceState state = new(
                instanceId,
                startedEvent.Name,
                startedEvent.Version ?? string.Empty,
                recoveredExecutionId,
                startedEvent.Input,
                startedEvent.Tags,
                startedEvent.ParentInstance,
                recoveredCreatedAt,
                recoveredLastUpdated,
                recoveredStatus,
                leaseId,
                appendOffset)
            {
                SerializedCustomStatus = reconstructed.CustomStatus,
            };
            state.History.AddRange(reconstructed.CommittedEvents);
            foreach (string childId in reconstructed.ChildInstanceIds)
            {
                state.ChildInstanceIds.Add(childId);
            }

            if (!this.activeInstances.TryAdd(instanceId, state))
            {
                return true;
            }

            leaseTransferred = true;
            this.StartLeaseRenewal(state);

            // Re-queue any cold unprocessed input events appended after the last committed turn.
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

            // Re-arm unresolved timers.
            foreach (TimerCreatedEvent openTimer in reconstructed.OpenTimers)
            {
                this.ScheduleDurableTimer(state, state.ExecutionId, openTimer.EventId, openTimer.FireAt);
            }

            // Reconcile unresolved sub-orchestrations.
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
        finally
        {
            if (!leaseTransferred)
            {
                await this.store.ReleaseLeaseAsync(instanceBlobName, leaseId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    async Task ReconcileOpenSubOrchestrationAsync(
        ActiveInstanceState parentState,
        SubOrchestrationInstanceCreatedEvent openSub,
        CancellationToken cancellationToken)
    {
        string childBlobName = BlobNaming.InstanceBlobName(openSub.InstanceId);
        BlobPropertiesData? childProps = await this.store.GetPropertiesAsync(childBlobName, cancellationToken)
            .ConfigureAwait(false);

        if (childProps is null)
        {
            // Crashed after committing SubOrchestrationInstanceCreatedEvent on parent before creating child.
            ParentInstanceInfo parentInfo = new(
                openSub.EventId,
                parentState.Name,
                parentState.Version,
                new OrchestrationInstance(parentState.InstanceId, parentState.ExecutionId));

            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await this.CreateOrchestrationCoreAsync(
                            openSub.Name,
                            openSub.Version,
                            openSub.InstanceId,
                            openSub.Input,
                            openSub.Tags,
                            scheduledStartTime: null,
                            dedupeStatuses: [],
                            parentInstance: parentInfo,
                            parentTraceContext: openSub.ParentTraceContext,
                            cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(
                            ex,
                            "Failed to re-create missing sub-orchestration '{SubInstanceId}' during recovery.",
                            openSub.InstanceId);
                    }
                },
                CancellationToken.None);
            return;
        }

        if (BlobNaming.TryReadMetadataSummary(childProps.Metadata, out InstanceMetadataSummary? childSummary)
            && IsTerminal(childSummary.Status))
        {
            // Child already completed before crash, before parent recorded its completion.
            BlobDownloadData? childDownload = await this.store.DownloadAsync(childBlobName, cancellationToken)
                .ConfigureAwait(false);
            if (childDownload is not null)
            {
                IReadOnlyList<HistoryLogBatch> childBatches = this.serializer.Deserialize(childDownload.Content, out _);
                ReconstructedLogState childState = ReconstructFromBatches(childBatches);
                if (childState.ExecutionCompleted is { } childCompleted)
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
            if (state.IsFenced || IsTerminal(state.Status) || !string.Equals(state.ExecutionId, executionId, StringComparison.Ordinal))
            {
                return;
            }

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

        foreach (HistoryLogBatch batch in batches)
        {
            if (batch.IsUnprocessedInput)
            {
                trailingUnprocessed.AddRange(batch.Events);
                continue;
            }

            // A committed turn consumes any prior cold unprocessed input batches.
            trailingUnprocessed.Clear();

            if (batch.HasCustomStatusUpdate)
            {
                customStatus = batch.CustomStatus;
            }

            foreach (HistoryEvent ev in batch.Events)
            {
                committed.Add(ev);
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
                        break;
                    case SubOrchestrationInstanceFailedEvent subFailed:
                        openSubs.Remove(subFailed.TaskScheduledId);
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
            ChildInstanceIds: childInstanceIds);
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
        IReadOnlySet<string> ChildInstanceIds);
}
