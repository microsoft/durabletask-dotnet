// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.AzureBlobStorage;

public sealed partial class AzureBlobDurableTaskBackend
{
    void TriggerTurnLoop(ActiveInstanceState state)
    {
        lock (state.SyncRoot)
        {
            if (state.IsFenced || state.IsTurnLoopScheduled || IsTerminal(state.Status) || state.Inbox.Count == 0)
            {
                return;
            }

            state.IsTurnLoopScheduled = true;
        }

        _ = Task.Run(() => this.DrainInstanceTurnsAsync(state));
    }

    async Task DrainInstanceTurnsAsync(ActiveInstanceState state)
    {
        CancellationToken stoppingToken = this.workerCts?.Token ?? this.disposeCts.Token;

        while (true)
        {
            try
            {
                await state.TurnGate.WaitAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (state.SyncRoot)
                {
                    state.IsTurnLoopScheduled = false;
                }

                return;
            }

            try
            {
                while (!state.IsFenced && !IsTerminal(state.Status) && !stoppingToken.IsCancellationRequested)
                {
                    List<PendingInboxItem> drained = [];
                    lock (state.SyncRoot)
                    {
                        if (state.Inbox.Count == 0)
                        {
                            state.IsTurnLoopScheduled = false;
                            return;
                        }

                        while (state.Inbox.Count > 0)
                        {
                            drained.Add(state.Inbox.Dequeue());
                        }
                    }

                    await this.ExecuteAndCommitTurnLockedAsync(state, drained, stoppingToken).ConfigureAwait(false);
                }

                // Instance became terminal, fenced, or stopping: settle any queued waiters cleanly.
                List<TaskCompletionSource> remainingWaiters = [];
                bool wasFenced;
                bool wasTerminal;
                lock (state.SyncRoot)
                {
                    state.IsTurnLoopScheduled = false;
                    wasFenced = state.IsFenced;
                    wasTerminal = IsTerminal(state.Status);
                    while (state.Inbox.Count > 0)
                    {
                        PendingInboxItem item = state.Inbox.Dequeue();
                        if (item.CommitTcs is not null)
                        {
                            remainingWaiters.Add(item.CommitTcs);
                        }
                    }
                }

                if (wasTerminal || state.IsTerminalFinalized)
                {
                    await state.DisposeExtendedSessionAsync().ConfigureAwait(false);
                }

                if (remainingWaiters.Count > 0)
                {
                    if (wasFenced)
                    {
                        FailWaiters(remainingWaiters, new BlobLeaseFencedException($"Instance '{state.InstanceId}' lost its lease."));
                    }
                    else if (wasTerminal)
                    {
                        // T02: Do not acknowledge queued waiters on a speculative terminal status until terminal flush is durable.
                        try
                        {
                            await state.CompletedTcs.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
                            CompleteWaiters(remainingWaiters);
                        }
                        catch (Exception ex)
                        {
                            FailWaiters(remainingWaiters, ex);
                        }
                    }
                    else
                    {
                        FailWaiters(remainingWaiters, new OperationCanceledException("Worker is stopping."));
                    }
                }

                return;
            }
            catch (Exception ex)
            {
                this.logger.LogError(
                    ex,
                    "Unhandled error draining turns for instance '{InstanceId}'; relinquishing ownership for storage recovery.",
                    state.InstanceId);
                lock (state.SyncRoot)
                {
                    state.IsTurnLoopScheduled = false;
                }

                await this.FenceAndScheduleRecoveryAsync(state).ConfigureAwait(false);
                return;
            }
            finally
            {
                state.TurnGate.Release();
            }
        }
    }

    const int ReservedTerminalBlocks = 4;
    const long ReservedTerminalHistoryBytes = 16 * 1024;
    const int MaxPendingPipelineTurns = 32;
    const long MaxPendingPipelineBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Executes one orchestration turn in memory, dispatches activities and timers immediately (Beskar-style
    /// pipelined execution), and queues the turn's history batch + outbox messages + client persistence waiters
    /// onto the instance's single-writer background <c>FlushLoop</c>.
    /// Caller must hold <see cref="ActiveInstanceState.TurnGate"/>.
    /// </summary>
    async Task ExecuteAndCommitTurnLockedAsync(
        ActiveInstanceState state,
        List<PendingInboxItem> inboxItems,
        CancellationToken cancellationToken)
    {
        WorkerRuntimeContext? runtime = Volatile.Read(ref this.workerContext);
        if (runtime is null || state.IsFenced || string.IsNullOrEmpty(state.ETag))
        {
            FailWaiters(inboxItems, new InvalidOperationException("Worker is not running or instance was fenced."));
            return;
        }

        if (IsTerminal(state.Status))
        {
            await SettleWaitersAfterTerminalBarrierAsync(state, inboxItems, cancellationToken).ConfigureAwait(false);
            return;
        }

        // T14: Apply per-instance pipeline backpressure before claiming an orchestration concurrency permit.
        await AwaitPipelineBackpressureAsync(state, cancellationToken).ConfigureAwait(false);

        await this.orchestrationConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<PendingInboxItem> currentInbox = inboxItems;

        try
        {
            while (true)
            {
                if (state.IsFenced || string.IsNullOrEmpty(state.ETag))
                {
                    BlobLeaseFencedException lostEx = new("Instance ownership was fenced.");
                    FailWaiters(currentInbox, lostEx);
                    return;
                }

                if (IsTerminal(state.Status))
                {
                    await SettleWaitersAfterTerminalBarrierAsync(state, currentInbox, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (state.IsEvicted)
                {
                    await this.ReloadEvictedInstanceLockedAsync(state, cancellationToken).ConfigureAwait(false);
                    if (IsTerminal(state.Status))
                    {
                        await SettleWaitersAfterTerminalBarrierAsync(state, currentInbox, cancellationToken).ConfigureAwait(false);
                        return;
                    }
                }

                // Deduplicate any inbox/outbox messages that were already committed OR duplicated within this same batch.
                List<PendingInboxItem> effectiveInbox = new(currentInbox.Count);
                List<string> newProcessedMsgIds = [];
                List<TaskCompletionSource> duplicateInBatchWaiters = [];
                HashSet<string> seenInBatch = new(StringComparer.Ordinal);
                foreach (PendingInboxItem item in currentInbox)
                {
                    if (!string.IsNullOrEmpty(item.MessageId))
                    {
                        if (state.ProcessedMessageIds.Contains(item.MessageId))
                        {
                            item.CommitTcs?.TrySetResult();
                            continue;
                        }

                        if (!seenInBatch.Add(item.MessageId))
                        {
                            if (item.CommitTcs is not null)
                            {
                                duplicateInBatchWaiters.Add(item.CommitTcs);
                            }

                            continue;
                        }

                        newProcessedMsgIds.Add(item.MessageId);
                    }

                    effectiveInbox.Add(item);
                }

                if (effectiveInbox.Count == 0)
                {
                    CompleteWaiters(duplicateInBatchWaiters);
                    return;
                }

                List<Func<Task>> localEffects = [];
                List<OutboxMessageRecord> outboxMessages = [];
                List<TaskCompletionSource> turnWaiters = new(effectiveInbox.Count + duplicateInBatchWaiters.Count);
                foreach (PendingInboxItem item in effectiveInbox)
                {
                    if (item.CommitTcs is not null)
                    {
                        turnWaiters.Add(item.CommitTcs);
                    }
                }

                turnWaiters.AddRange(duplicateInBatchWaiters);

                bool metadataSyncRequired = false;
                DateTimeOffset turnStart = this.UtcNow();
                List<HistoryEvent> newEvents = new(effectiveInbox.Count + 1)
                {
                    new OrchestratorStartedEvent(-1, turnStart),
                };

                OrchestrationRuntimeStatus previousStatus = state.Status;
                OrchestrationRuntimeStatus nextStatus = previousStatus == OrchestrationRuntimeStatus.Pending
                    ? OrchestrationRuntimeStatus.Running
                    : previousStatus;

                foreach (PendingInboxItem item in effectiveInbox)
                {
                    if (item.RequireMetadataSync)
                    {
                        metadataSyncRequired = true;
                    }

                    // Apply suspend/resume status transitions in exact inbox arrival order.
                    if (item.Event is ExecutionSuspendedEvent && !IsTerminal(nextStatus))
                    {
                        nextStatus = OrchestrationRuntimeStatus.Suspended;
                    }
                    else if (item.Event is ExecutionResumedEvent && nextStatus == OrchestrationRuntimeStatus.Suspended)
                    {
                        nextStatus = OrchestrationRuntimeStatus.Running;
                    }

                    newEvents.Add(item.Event);
                }

                OrchestrationExecutionResult result = await RunOrchestrationTurnAsync(
                    runtime,
                    state,
                    newEvents).ConfigureAwait(false);

                DateTimeOffset commitTime = this.UtcNow();
                List<HistoryEvent> batchEvents = new(newEvents.Count + result.Actions.Count + 1);
                batchEvents.AddRange(newEvents);

                CompleteOrchestrationAction? continueAsNewAction = null;
                CompleteOrchestrationAction? terminalAction = null;
                List<string> newChildren = [];
                int outboxSeq = state.History.Count;

                foreach (OrchestratorAction action in result.Actions)
                {
                    switch (action)
                    {
                        case ScheduleTaskAction scheduleTask:
                            batchEvents.Add(new TaskScheduledEvent(
                                scheduleTask.Id,
                                commitTime,
                                scheduleTask.Name,
                                scheduleTask.Version,
                                scheduleTask.Input,
                                ParentTraceContext: scheduleTask.ParentTraceContext,
                                Tags: scheduleTask.Tags));

                            ActivityExecutionRequest actReq = new(
                                new OrchestrationInstance(state.InstanceId, state.ExecutionId),
                                scheduleTask.Name,
                                scheduleTask.Version,
                                scheduleTask.Id,
                                scheduleTask.Input,
                                scheduleTask.Tags,
                                scheduleTask.ParentTraceContext);
                            localEffects.Add(() => this.DispatchActivityAsync(runtime, state, actReq));
                            break;

                        case CreateSubOrchestrationAction subOrch:
                            batchEvents.Add(new SubOrchestrationInstanceCreatedEvent(
                                subOrch.Id,
                                commitTime,
                                subOrch.InstanceId,
                                subOrch.Name,
                                subOrch.Version,
                                subOrch.Input,
                                ParentTraceContext: subOrch.ParentTraceContext,
                                Tags: subOrch.Tags));
                            newChildren.Add(subOrch.InstanceId);

                            ParentInstanceInfo parentInfo = new(
                                subOrch.Id,
                                state.Name,
                                state.Version,
                                new OrchestrationInstance(state.InstanceId, state.ExecutionId));

                            string? invalidSubIdReason = null;
                            try
                            {
                                BlobNaming.ValidateInstanceId(subOrch.InstanceId);
                            }
                            catch (ArgumentException argEx)
                            {
                                invalidSubIdReason = argEx.Message;
                            }

                            if (string.Equals(subOrch.InstanceId, state.InstanceId, StringComparison.Ordinal))
                            {
                                outboxMessages.Add(CreateSubOrchestrationCompletionOutbox(
                                    sourceInstanceId: subOrch.InstanceId,
                                    sourceExecutionId: state.ExecutionId,
                                    parentInstanceId: state.InstanceId,
                                    parentExecutionId: state.ExecutionId,
                                    taskScheduledId: subOrch.Id,
                                    status: OrchestrationRuntimeStatus.Failed,
                                    output: null,
                                    failure: new TaskFailureDetails(
                                        "InvalidOperationException",
                                        $"Sub-orchestration cannot use the same instance ID '{subOrch.InstanceId}' as its parent.",
                                        StackTrace: null,
                                        InnerFailure: null,
                                        Properties: null,
                                        IsNonRetriable: true)));
                            }
                            else if (invalidSubIdReason is not null)
                            {
                                // W08: Reject invalid explicit child IDs immediately with a durable failure completion to parent.
                                outboxMessages.Add(CreateSubOrchestrationCompletionOutbox(
                                    sourceInstanceId: subOrch.InstanceId,
                                    sourceExecutionId: state.ExecutionId,
                                    parentInstanceId: state.InstanceId,
                                    parentExecutionId: state.ExecutionId,
                                    taskScheduledId: subOrch.Id,
                                    status: OrchestrationRuntimeStatus.Failed,
                                    output: null,
                                    failure: new TaskFailureDetails(
                                        "ArgumentException",
                                        invalidSubIdReason,
                                        StackTrace: null,
                                        InnerFailure: null,
                                        Properties: null,
                                        IsNonRetriable: true)));
                            }
                            else
                            {
                                string childExecId = Guid.NewGuid().ToString("N");
                                ExecutionStartedEvent childStart = new(
                                    EventId: -1,
                                    Timestamp: commitTime,
                                    Name: subOrch.Name,
                                    Version: subOrch.Version ?? string.Empty,
                                    Input: subOrch.Input,
                                    OrchestrationInstance: new OrchestrationInstance(subOrch.InstanceId, childExecId),
                                    ParentInstance: parentInfo,
                                    ParentTraceContext: subOrch.ParentTraceContext,
                                    Tags: subOrch.Tags);

                                outboxMessages.Add(new OutboxMessageRecord(
                                    MessageId: $"{state.ExecutionId}-{outboxSeq++:D10}-sub-{subOrch.Id:D10}",
                                    Kind: MessageKinds.StartOrchestration,
                                    TargetInstanceId: subOrch.InstanceId,
                                    StartEvent: childStart));
                            }

                            break;

                        case CreateTimerAction createTimer:
                            batchEvents.Add(new TimerCreatedEvent(createTimer.Id, commitTime, createTimer.FireAt));
                            string timerExecId = state.ExecutionId;
                            int timerId = createTimer.Id;
                            DateTimeOffset fireAt = createTimer.FireAt;
                            localEffects.Add(() =>
                            {
                                this.ScheduleDurableTimer(state, timerExecId, timerId, fireAt);
                                return Task.CompletedTask;
                            });
                            break;

                        case SendEventAction sendEvent:
                            batchEvents.Add(new EventSentEvent(
                                sendEvent.Id,
                                commitTime,
                                sendEvent.Instance.InstanceId,
                                sendEvent.EventName,
                                sendEvent.EventData));

                            outboxMessages.Add(new OutboxMessageRecord(
                                MessageId: $"{state.ExecutionId}-{outboxSeq++:D10}-ev-{sendEvent.Id:D10}",
                                Kind: MessageKinds.RaiseEvent,
                                TargetInstanceId: sendEvent.Instance.InstanceId,
                                TargetExecutionId: sendEvent.Instance.ExecutionId,
                                Event: new EventRaisedEvent(-1, commitTime, sendEvent.EventName, sendEvent.EventData)));
                            break;

                        case TerminateOrchestrationAction terminateAction:
                            outboxMessages.Add(new OutboxMessageRecord(
                                MessageId: $"{state.ExecutionId}-{outboxSeq++:D10}-term",
                                Kind: MessageKinds.Terminate,
                                TargetInstanceId: terminateAction.InstanceId,
                                Event: new ExecutionTerminatedEvent(-1, commitTime, terminateAction.Reason, terminateAction.Recurse),
                                Recursive: terminateAction.Recurse));
                            break;

                        case CompleteOrchestrationAction complete:
#pragma warning disable CS0618 // ContinuedAsNew is the runtime wire status for ContinueAsNew.
                            if (complete.OrchestrationStatus == OrchestrationRuntimeStatus.ContinuedAsNew)
#pragma warning restore CS0618
                            {
                                continueAsNewAction = complete;
                                batchEvents.Add(new ContinueAsNewEvent(complete.Id, commitTime, complete.Result));
                            }
                            else
                            {
                                terminalAction = complete;
                                nextStatus = complete.OrchestrationStatus;
                                batchEvents.Add(new ExecutionCompletedEvent(
                                    complete.Id,
                                    commitTime,
                                    complete.OrchestrationStatus,
                                    complete.Result,
                                    complete.FailureDetails));
                            }

                            break;
                    }
                }

                // If terminal child orchestration, commit its parent completion notification atomically in the outbox.
                if (terminalAction is not null
                    && state.ParentInstance is { OrchestrationInstance: { } parentInst } parent)
                {
                    outboxMessages.Add(CreateSubOrchestrationCompletionOutbox(
                        sourceInstanceId: state.InstanceId,
                        sourceExecutionId: state.ExecutionId,
                        parentInstanceId: parentInst.InstanceId,
                        parentExecutionId: parentInst.ExecutionId,
                        taskScheduledId: parent.TaskScheduledId,
                        status: nextStatus,
                        output: terminalAction.Result,
                        failure: terminalAction.FailureDetails));
                }

                batchEvents.Add(new OrchestratorCompletedEvent(-1, commitTime));

                // Update authoritative in-memory state immediately so subsequent turns can overlap with persistence.
                state.History.AddRange(batchEvents);
                foreach (string msgId in newProcessedMsgIds)
                {
                    state.RecordProcessedMessageId(msgId);
                }

                foreach (string childId in newChildren)
                {
                    state.ChildInstanceIds.Add(childId);
                }

                bool customStatusChanged = !string.Equals(state.SerializedCustomStatus, result.CustomStatus, StringComparison.Ordinal);
                if (customStatusChanged)
                {
                    state.SerializedCustomStatus = result.CustomStatus;
                }

                // Simplified 3-step ContinueAsNew (no ContinueAsNewSeed in HistoryLogBatch, no old-blob append, no special
                // recovery Case 1): deliver all undelivered + pending outbox messages -> upload normal active/pNNN/{id}/{nextExec}
                // marker -> atomically reset instances/{id} under If-Match ETag -> delete old active marker -> run generation N+1.
                if (continueAsNewAction is not null)
                {
                    string nextExecutionId = Guid.NewGuid().ToString("N");
                    string nextVersion = !string.IsNullOrWhiteSpace(continueAsNewAction.NewVersion)
                        ? continueAsNewAction.NewVersion
                        : state.Version;

                    List<HistoryEvent> carryover = continueAsNewAction.CarryoverEvents is { Count: > 0 }
                        ? [.. continueAsNewAction.CarryoverEvents]
                        : [];

                    ExecutionStartedEvent newStart = new(
                        EventId: -1,
                        Timestamp: commitTime,
                        Name: state.Name,
                        Version: nextVersion,
                        Input: continueAsNewAction.Result,
                        OrchestrationInstance: new OrchestrationInstance(state.InstanceId, nextExecutionId),
                        ParentInstance: state.ParentInstance,
                        Tags: state.Tags.Count > 0 ? state.Tags : null);

                    bool resetCommitted = await this.CommitContinueAsNewResetLockedAsync(
                        state,
                        newStart,
                        carryover,
                        outboxMessages,
                        turnWaiters,
                        commitTime,
                        cancellationToken).ConfigureAwait(false);
                    if (!resetCommitted)
                    {
                        return;
                    }

                    List<PendingInboxItem> nextGenerationItems = new(1 + carryover.Count)
                    {
                        new PendingInboxItem(newStart),
                    };
                    foreach (HistoryEvent ev in carryover)
                    {
                        nextGenerationItems.Add(new PendingInboxItem(ev));
                    }

                    currentInbox = nextGenerationItems;
                    continue;
                }

                // T01: Persist any newly acknowledged outbox message IDs alongside this turn so recovery never replays them.
                List<string>? outboxAcks = state.DrainPendingOutboxAcks();
                bool statusChanged = nextStatus != previousStatus;
                HistoryLogBatch logBatch = new(
                    batchEvents,
                    CustomStatus: customStatusChanged ? result.CustomStatus : null,
                    HasCustomStatusUpdate: customStatusChanged)
                {
                    OutboxMessages = outboxMessages.Count > 0 ? outboxMessages : null,
                    ProcessedMessageIds = newProcessedMsgIds.Count > 0 ? newProcessedMsgIds : null,
                    AcknowledgedOutboxMessageIds = outboxAcks,
                };

                ReadOnlyMemory<byte> encodedBytes = this.serializer.Serialize(logBatch);
                int estimatedBlocks = Math.Max(1, (encodedBytes.Length + this.options.MaxAppendBlockSizeBytes - 1) / this.options.MaxAppendBlockSizeBytes);

                // T03, T06 & U08: Check block and history-size budgets atomically (including in-flight flush!) BEFORE dispatching effects.
                long committedBytesSnapshot;
                int committedBlocksSnapshot;
                long pendingBytes;
                int pendingBlocks;
                lock (state.SyncRoot)
                {
                    committedBytesSnapshot = state.AppendOffset;
                    committedBlocksSnapshot = state.CommittedBlockCount;
                    pendingBytes = state.PendingEstimatedBytes;
                    pendingBlocks = state.PendingEstimatedBlocks;
                }

                int usableBlockLimit = Math.Max(2, this.options.MaxAppendBlobBlocks - ReservedTerminalBlocks);
                long usableByteLimit = Math.Max(16 * 1024L, this.options.MaxHistoryBlobSizeBytes - ReservedTerminalHistoryBytes);
                bool blockLimitExceeded = committedBlocksSnapshot + pendingBlocks + estimatedBlocks > usableBlockLimit;
                bool sizeLimitExceeded = committedBytesSnapshot + pendingBytes + encodedBytes.Length > usableByteLimit;

                if (blockLimitExceeded || sizeLimitExceeded)
                {
                    (HistoryLogBatch compactFailureBatch, ReadOnlyMemory<byte> failureBytes, TaskFailureDetails limitFailure, List<OutboxMessageRecord> failureOutbox)
                        = this.BuildLimitExceededFailureBatch(
                            state,
                            commitTime,
                            blockLimitExceeded,
                            projectedBlocks: committedBlocksSnapshot + pendingBlocks + estimatedBlocks,
                            projectedBytes: committedBytesSnapshot + pendingBytes + encodedBytes.Length,
                            usableBlockLimit,
                            includeMinimalStartEvent: committedBytesSnapshot == 0 && pendingBytes == 0);

                    localEffects.Clear();
                    nextStatus = OrchestrationRuntimeStatus.Failed;
                    state.Status = OrchestrationRuntimeStatus.Failed;
                    state.SerializedOutput = limitFailure.ErrorMessage;
                    state.FailureDetails = limitFailure;
                    state.LastUpdatedAt = commitTime;

                    PendingFlushRecord limitFlushRecord = new(
                        Batch: compactFailureBatch,
                        SerializedBytes: failureBytes,
                        EstimatedBlocks: 1,
                        Waiters: turnWaiters,
                        OutboxMessages: failureOutbox,
                        StatusAfterTurn: OrchestrationRuntimeStatus.Failed,
                        RequireMetadataSync: true,
                        IsTerminal: true,
                        CommitTime: commitTime,
                        SerializedOutput: limitFailure.ErrorMessage,
                        FailureDetails: limitFailure);

                    this.EnqueuePendingFlush(state, limitFlushRecord);
                    return;
                }

                state.Status = nextStatus;
                state.LastUpdatedAt = commitTime;
                if (terminalAction is not null)
                {
                    state.SerializedOutput = terminalAction.Result;
                    state.FailureDetails = terminalAction.FailureDetails;
                }

                PendingFlushRecord flushRecord = new(
                    Batch: logBatch,
                    SerializedBytes: encodedBytes,
                    EstimatedBlocks: estimatedBlocks,
                    Waiters: turnWaiters,
                    OutboxMessages: outboxMessages,
                    StatusAfterTurn: nextStatus,
                    RequireMetadataSync: statusChanged || metadataSyncRequired,
                    IsTerminal: IsTerminal(nextStatus),
                    CommitTime: commitTime,
                    SerializedOutput: state.SerializedOutput,
                    FailureDetails: state.FailureDetails,
                    SerializedCustomStatus: customStatusChanged ? result.CustomStatus : null,
                    HasCustomStatusUpdate: customStatusChanged);

                // Queue durability flush and immediately dispatch local activities/timers concurrently (Beskar pipeline).
                this.EnqueuePendingFlush(state, flushRecord);
                this.DispatchLocalEffects(state, localEffects);
                return;
            }
        }
        catch (BlobLeaseFencedException fencedEx)
        {
            this.logger.LogWarning(
                fencedEx,
                "Orchestration '{InstanceId}' was fenced during turn; aborting local instance.",
                state.InstanceId);
            await this.FenceAndScheduleRecoveryIfPartitionOwnedAsync(state).ConfigureAwait(false);
            FailWaiters(currentInbox, fencedEx);
            return;
        }
        catch (Exception ex)
        {
            await state.DisposeExtendedSessionAsync().ConfigureAwait(false);
            FailWaiters(currentInbox, ex);
            throw;
        }
        finally
        {
            this.orchestrationConcurrency.Release();
        }
    }

    static async Task AwaitPipelineBackpressureAsync(ActiveInstanceState state, CancellationToken cancellationToken)
    {
        while (!state.IsFenced && !IsTerminal(state.Status))
        {
            // U04: Check overload predicate and capture flushProgressTcs under the SAME SyncRoot lock so no wakeup is ever lost.
            Task? waitTask = null;
            lock (state.SyncRoot)
            {
                if (state.PendingFlushes.Count >= MaxPendingPipelineTurns
                    || state.PendingEstimatedBytes >= MaxPendingPipelineBytes)
                {
                    waitTask = state.GetFlushProgressTaskLocked();
                }
            }

            if (waitTask is null)
            {
                return;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    static async Task SettleWaitersAfterTerminalBarrierAsync(
        ActiveInstanceState state,
        List<PendingInboxItem> items,
        CancellationToken cancellationToken)
    {
        bool anyWaiters = false;
        foreach (PendingInboxItem item in items)
        {
            if (item.CommitTcs is not null)
            {
                anyWaiters = true;
                break;
            }
        }

        if (!anyWaiters)
        {
            return;
        }

        try
        {
            await state.CompletedTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            CompleteWaiters(items);
        }
        catch (Exception ex)
        {
            FailWaiters(items, ex);
        }
    }

    /// <summary>
    /// Executes the 3-step ContinueAsNew transition while holding both <see cref="ActiveInstanceState.TurnGate"/>
    /// (caller) and <see cref="ActiveInstanceState.FlushGate"/> (acquired here, preserving global lock order
    /// TurnGate -&gt; FlushGate -&gt; SyncRoot):
    /// 1) Flush all prior undelivered + pending outbox messages;
    /// 2) Write normal next-generation active marker <c>active/pNNN/{id}/{nextExec}</c>;
    /// 3) Atomically reset <c>instances/{id}</c> under <c>If-Match: ETag</c> and delete old marker.
    /// </summary>
    async Task<bool> CommitContinueAsNewResetLockedAsync(
        ActiveInstanceState state,
        ExecutionStartedEvent newStart,
        List<HistoryEvent> carryover,
        List<OutboxMessageRecord> currentTurnOutbox,
        List<TaskCompletionSource> turnWaiters,
        DateTimeOffset commitTime,
        CancellationToken cancellationToken)
    {
        string nextExecutionId = newStart.OrchestrationInstance!.ExecutionId!;
        string nextVersion = newStart.Version ?? string.Empty;
        string previousExecutionId = state.ExecutionId;
        string previousActiveBlob = state.ActiveBlobName;
        string? previousActiveETag = state.ActiveBlobETag;
        string nextActiveBlob = BlobNaming.ActiveBlobName(state.PartitionId, state.InstanceId, nextExecutionId);
        List<TaskCompletionSource> allWaiters = [.. turnWaiters];
        string? nextActiveETag = null;
        bool resetAttempted = false;

        await state.FlushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (state.IsFenced || state.IsTerminalFinalized)
            {
                Exception ex = new BlobLeaseFencedException($"Instance '{state.InstanceId}' was fenced before ContinueAsNew reset.");
                FailWaiters(allWaiters, ex);
                return false;
            }

            if (!this.ownedPartitions.TryGetValue(state.PartitionId, out OwnedPartitionState? partition)
                || partition.IsFenced
                || this.UtcNow() >= partition.LeaseExpiresAtUtc
                || partition.Epoch != state.PartitionEpoch)
            {
                throw new BlobLeaseFencedException($"Partition {state.PartitionId} ownership expired before ContinueAsNew reset of '{state.InstanceId}'.");
            }

            // Collect any unflushed prior turns' records so we can persist them cleanly if the marker size check fails (V06),
            // or fold their outbox messages + waiters into the next-generation marker if reset proceeds.
            List<PendingFlushRecord> drainedPriorFlushes = [];
            List<OutboxMessageRecord> pendingOutbox = [];
            foreach (KeyValuePair<string, OutboxMessageRecord> existing in state.UndeliveredOutbox.ToArray())
            {
                pendingOutbox.Add(existing.Value);
            }

            lock (state.SyncRoot)
            {
                while (state.PendingFlushes.Count > 0)
                {
                    PendingFlushRecord prior = state.PendingFlushes.Dequeue();
                    drainedPriorFlushes.Add(prior);
                    pendingOutbox.AddRange(prior.OutboxMessages);
                }
            }

            pendingOutbox.AddRange(currentTurnOutbox);
            // Deduplicate and order deterministically by MessageId.
            Dictionary<string, OutboxMessageRecord> dedupedOutbox = new(StringComparer.Ordinal);
            foreach (OutboxMessageRecord msg in pendingOutbox)
            {
                dedupedOutbox[msg.MessageId] = msg;
            }

            List<OutboxMessageRecord> orderedOutbox = [.. dedupedOutbox.Values];
            orderedOutbox.Sort(CompareOutboxMessages);

            // Step 1: Build and size-validate the standard per-execution active marker for the next generation (U12).
            List<string> recentMsgIds = state.SnapshotRecentProcessedMessageIds();
            ActiveMarkerPayload nextMarkerPayload = new(
                ExecutionId: nextExecutionId,
                PendingStart: newStart,
                CarryoverEvents: carryover.Count > 0 ? carryover : null,
                RecentProcessedMessageIds: recentMsgIds.Count > 0 ? recentMsgIds : null,
                PendingOutbox: orderedOutbox.Count > 0 ? orderedOutbox : null);

            ReadOnlyMemory<byte> nextMarkerBytes = NdjsonHistoryLogSerializer.SerializeActiveMarker(nextMarkerPayload);
            long usableByteLimit = Math.Max(16 * 1024L, this.options.MaxHistoryBlobSizeBytes - ReservedTerminalHistoryBytes);
            if (nextMarkerBytes.Length > usableByteLimit)
            {
                // V06 & W06: Persist any valid prior drained flushes FIRST; fail their waiters explicitly on error so none strand!
                if (drainedPriorFlushes.Count > 0)
                {
                    bool priorTerminated;
                    try
                    {
                        priorTerminated = await this.PersistCoalescedFlushesLockedAsync(state, drainedPriorFlushes, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception priorEx)
                    {
                        FailFlushRecords(drainedPriorFlushes, priorEx);
                        throw;
                    }

                    if (priorTerminated)
                    {
                        CompleteWaiters(turnWaiters);
                        state.SignalFlushProgress();
                        return false;
                    }
                }

                // U12: Never upload an unreadable oversized ContinueAsNew marker; fail cleanly on the current blob instead.
                int usableBlockLimit = Math.Max(2, this.options.MaxAppendBlobBlocks - ReservedTerminalBlocks);
                (HistoryLogBatch compactFailureBatch, ReadOnlyMemory<byte> failureBytes, TaskFailureDetails limitFailure, List<OutboxMessageRecord> failureOutbox)
                    = this.BuildLimitExceededFailureBatch(
                        state,
                        commitTime,
                        blockLimitExceeded: false,
                        projectedBlocks: state.CommittedBlockCount + 1,
                        projectedBytes: nextMarkerBytes.Length,
                        usableBlockLimit,
                        includeMinimalStartEvent: state.AppendOffset == 0);

                BlobWriteResult failAppend = await this.store.AppendBytesAsync(
                    state.InstanceBlobName,
                    failureBytes,
                    state.ETag,
                    state.AppendOffset,
                    this.options.MaxAppendBlockSizeBytes,
                    cancellationToken).ConfigureAwait(false);

                lock (state.SyncRoot)
                {
                    state.ETag = failAppend.ETag;
                    state.AppendOffset = failAppend.ContentLength;
                    state.CommittedBlockCount = failAppend.CommittedBlockCount;
                    state.PendingEstimatedBytes = 0;
                    state.PendingEstimatedBlocks = 0;
                    if (state.CommittedHistoryCount < state.History.Count)
                    {
                        state.History.RemoveRange(state.CommittedHistoryCount, state.History.Count - state.CommittedHistoryCount);
                    }

                    state.History.AddRange(compactFailureBatch.Events);
                    state.CommittedHistoryCount = state.History.Count;
                }

                state.Status = OrchestrationRuntimeStatus.Failed;
                state.SerializedOutput = limitFailure.ErrorMessage;
                state.FailureDetails = limitFailure;
                state.LastUpdatedAt = commitTime;
                state.CommittedLastUpdatedAt = commitTime;

                foreach (OutboxMessageRecord msg in failureOutbox)
                {
                    state.UndeliveredOutbox[msg.MessageId] = msg;
                }

                await this.FinalizeTerminalInstanceLockedAsync(state, OrchestrationRuntimeStatus.Failed, commitTime, cancellationToken)
                    .ConfigureAwait(false);
                state.CommittedStatus = OrchestrationRuntimeStatus.Failed;
                state.CommittedOutput = limitFailure.ErrorMessage;
                state.CommittedFailureDetails = limitFailure;
                state.MarkTerminalFinalized();
                CompleteWaiters(turnWaiters);
                state.StartedTcs.TrySetResult();
                state.CompletedTcs.TrySetResult();
                state.SignalFlushProgress();
                return false;
            }

            foreach (PendingFlushRecord prior in drainedPriorFlushes)
            {
                allWaiters.AddRange(prior.Waiters);
            }

            lock (state.SyncRoot)
            {
                state.PendingEstimatedBytes = 0;
                state.PendingEstimatedBlocks = 0;
            }

            nextActiveETag = await this.store.UploadBlockBlobAsync(
                nextActiveBlob,
                nextMarkerBytes,
                metadata: null,
                ifNoneMatch: false,
                cancellationToken).ConfigureAwait(false);

            // Step 2 (Linearization point): Reset instances/{id} to 0 bytes / 0 blocks fenced by current ETag.
            Dictionary<string, string> resetMetadata = BlobNaming.CreateBlobMetadata(
                state.InstanceId,
                state.Name,
                nextVersion,
                nextExecutionId,
                OrchestrationRuntimeStatus.Running,
                state.CreatedAt,
                commitTime,
                state.Tags,
                state.PartitionEpoch);

            resetAttempted = true;
            BlobWriteResult resetResult = await this.store.CreateAppendBlobAsync(
                state.InstanceBlobName,
                resetMetadata,
                expectedETag: state.ETag,
                ifNoneMatch: false,
                cancellationToken,
                contentType: this.instanceBlobContentType).ConfigureAwait(false);

            // Step 3: Drain OLD generation outbox acks BEFORE delivering new post-reset outbox (V01), so newly
            // delivered outbox acks survive into Turn 1 of generation N+1!
            state.DrainPendingOutboxAcks();
            state.UndeliveredOutbox.Clear();
            foreach (OutboxMessageRecord msg in orderedOutbox)
            {
                state.UndeliveredOutbox[msg.MessageId] = msg;
            }

            if (orderedOutbox.Count > 0)
            {
                try
                {
                    await this.FlushUndeliveredOutboxAsync(state, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception outboxEx)
                {
                    // Reset is already durable and outbox is safely stored in nextActiveBlob + UndeliveredOutbox;
                    // trigger background retry instead of aborting the committed generation!
                    this.logger.LogWarning(
                        outboxEx,
                        "Transient error delivering post-ContinueAsNew outbox for '{InstanceId}'; background retry will complete delivery.",
                        state.InstanceId);
                    this.TriggerOutboxDeliveryLoop(state);
                }
            }

            // Step 4: Best-effort delete of ONLY the old generation's active marker (U01: non-fatal after reset!).
            try
            {
                await this.store.DeleteBlobIfExistsAsync(
                    previousActiveBlob,
                    leaseId: null,
                    expectedETag: previousActiveETag,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception delEx)
            {
                this.logger.LogWarning(
                    delEx,
                    "Transient error deleting obsolete ContinueAsNew marker '{BlobName}'; recovery will clean it up.",
                    previousActiveBlob);
            }

            // Step 5: Reset in-memory execution state and preserve carried dedupe IDs for eviction reloads (V07).
            state.CancelScheduledTimers();
            await state.DisposeExtendedSessionAsync().ConfigureAwait(false);
            state.History.Clear();
            state.CommittedHistoryCount = 0;
            state.CarriedProcessedMessageIds = recentMsgIds.Count > 0 ? recentMsgIds : null;
            state.ActiveBlobName = nextActiveBlob;
            state.ActiveBlobETag = nextActiveETag;
            state.Version = nextVersion;
            state.SerializedInput = newStart.Input;
            state.SerializedOutput = null;
            state.SerializedCustomStatus = null;
            state.FailureDetails = null;
            state.CommittedOutput = null;
            state.CommittedCustomStatus = null;
            state.CommittedFailureDetails = null;
            state.Status = OrchestrationRuntimeStatus.Running;
            state.CommittedStatus = OrchestrationRuntimeStatus.Running;
            state.LastUpdatedAt = commitTime;
            state.CommittedLastUpdatedAt = commitTime;
            state.StartedTcs.TrySetResult();

            lock (state.SyncRoot)
            {
                state.ETag = resetResult.ETag;
                state.AppendOffset = 0;
                state.CommittedBlockCount = 0;
                state.ExecutionId = nextExecutionId;
                if (state.Inbox.Count > 0)
                {
                    int existingCount = state.Inbox.Count;
                    for (int i = 0; i < existingCount; i++)
                    {
                        PendingInboxItem queued = state.Inbox.Dequeue();
                        // Keep external/control messages for the next generation; drop stale internal activity/timer/child completions.
                        if (queued.Event is EventRaisedEvent
                            or ExecutionTerminatedEvent
                            or ExecutionSuspendedEvent
                            or ExecutionResumedEvent)
                        {
                            state.Inbox.Enqueue(queued);
                        }
                        else if (queued.CommitTcs is not null)
                        {
                            // U06: Settle discarded old-generation waiters (e.g., stale child completions) so inbox poller never hangs!
                            allWaiters.Add(queued.CommitTcs);
                        }
                    }
                }
            }

            CompleteWaiters(allWaiters);
            state.SignalFlushProgress();
            return true;
        }
        catch (Exception ex)
        {
            // V02: NEVER delete nextActiveBlob once Step 2 reset was attempted (even on HTTP 412 / BlobLeaseFencedException,
            // because Azure SDK retry after a dropped response can turn a committed reset into 412!). Recovery safely
            // cleans up any unmatched marker if reset truly did not commit.
            if (nextActiveETag is not null && !resetAttempted)
            {
                try
                {
                    await this.store.DeleteBlobIfExistsAsync(nextActiveBlob, leaseId: null, expectedETag: nextActiveETag, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            }

            FailWaiters(allWaiters, ex);
            throw;
        }
        finally
        {
            try
            {
                state.FlushGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    (HistoryLogBatch Batch, ReadOnlyMemory<byte> Bytes, TaskFailureDetails Failure, List<OutboxMessageRecord> Outbox)
        BuildLimitExceededFailureBatch(
            ActiveInstanceState state,
            DateTimeOffset commitTime,
            bool blockLimitExceeded,
            int projectedBlocks,
            long projectedBytes,
            int usableBlockLimit,
            bool includeMinimalStartEvent)
    {
        string errorType = blockLimitExceeded ? "AppendBlobBlockLimitExceeded" : "HistorySizeLimitExceeded";
        string errorMessage = blockLimitExceeded
            ? $"Orchestration '{state.InstanceId}' would reach {projectedBlocks} append blocks, " +
              $"exceeding the Azure Append Blob safety limit ({usableBlockLimit} of {this.options.MaxAppendBlobBlocks}). Use ContinueAsNew for long-running orchestrations."
            : $"Orchestration '{state.InstanceId}' history size ({projectedBytes} bytes) " +
              $"would exceed MaxHistoryBlobSizeBytes ({this.options.MaxHistoryBlobSizeBytes} bytes). Use ContinueAsNew for long-running orchestrations.";

        TaskFailureDetails limitFailure = new(
            ErrorType: errorType,
            ErrorMessage: errorMessage,
            StackTrace: null,
            InnerFailure: null,
            Properties: null,
            IsNonRetriable: true);

        List<OutboxMessageRecord> failureOutbox = [];
        if (state.ParentInstance is { OrchestrationInstance: { } limitParentInst } limitParent)
        {
            failureOutbox.Add(CreateSubOrchestrationCompletionOutbox(
                sourceInstanceId: state.InstanceId,
                sourceExecutionId: state.ExecutionId,
                parentInstanceId: limitParentInst.InstanceId,
                parentExecutionId: limitParentInst.ExecutionId,
                taskScheduledId: limitParent.TaskScheduledId,
                status: OrchestrationRuntimeStatus.Failed,
                output: null,
                failure: limitFailure));
        }

        List<HistoryEvent> events = new(includeMinimalStartEvent ? 4 : 3)
        {
            new OrchestratorStartedEvent(-1, commitTime),
        };
        if (includeMinimalStartEvent)
        {
            // T06: Keep Turn-1 limit failures self-contained and recoverable by including a minimal ExecutionStartedEvent (null input).
            events.Add(new ExecutionStartedEvent(
                EventId: -1,
                Timestamp: state.CreatedAt,
                Name: state.Name,
                Version: state.Version,
                Input: null,
                OrchestrationInstance: new OrchestrationInstance(state.InstanceId, state.ExecutionId),
                ParentInstance: state.ParentInstance,
                Tags: state.Tags.Count > 0 ? state.Tags : null));
        }

        events.Add(new ExecutionCompletedEvent(-1, commitTime, OrchestrationRuntimeStatus.Failed, errorMessage, limitFailure));
        events.Add(new OrchestratorCompletedEvent(-1, commitTime));

        HistoryLogBatch compactFailureBatch = new(events)
        {
            OutboxMessages = failureOutbox.Count > 0 ? failureOutbox : null,
        };
        ReadOnlyMemory<byte> failureBytes = this.serializer.Serialize(compactFailureBatch);
        return (compactFailureBatch, failureBytes, limitFailure, failureOutbox);
    }

    void EnqueuePendingFlush(ActiveInstanceState state, PendingFlushRecord record)
    {
        bool shouldStartLoop;
        lock (state.SyncRoot)
        {
            if (state.IsFenced || state.IsTerminalFinalized)
            {
                Exception ex = state.IsFenced
                    ? new BlobLeaseFencedException($"Instance '{state.InstanceId}' was fenced.")
                    : new InvalidOperationException($"Instance '{state.InstanceId}' already finalized.");
                FailWaiters(record.Waiters, ex);
                return;
            }

            shouldStartLoop = EnqueuePendingFlushLocked(state, record);
        }

        if (shouldStartLoop)
        {
            _ = Task.Run(() => this.DrainInstanceFlushesAsync(state));
        }
    }

    /// <summary>
    /// Enqueues a flush record while caller already holds <see cref="ActiveInstanceState.SyncRoot"/>.
    /// Returns <c>true</c> if caller must start <see cref="DrainInstanceFlushesAsync"/> after releasing the lock.
    /// </summary>
    static bool EnqueuePendingFlushLocked(ActiveInstanceState state, PendingFlushRecord record)
    {
        state.PendingFlushes.Enqueue(record);
        state.PendingEstimatedBytes += record.SerializedBytes.Length;
        state.PendingEstimatedBlocks += record.EstimatedBlocks;
        if (!state.IsFlushLoopScheduled)
        {
            state.IsFlushLoopScheduled = true;
            return true;
        }

        return false;
    }

    async Task DrainInstanceFlushesAsync(ActiveInstanceState state)
    {
        CancellationToken stoppingToken = this.workerCts?.Token ?? this.disposeCts.Token;

        try
        {
            await state.FlushGate.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (state.SyncRoot)
            {
                state.IsFlushLoopScheduled = false;
            }

            return;
        }

        state.IsFlushInFlight = true;
        List<PendingFlushRecord> currentBatch = [];
        try
        {
            while (!state.IsFenced && !state.IsTerminalFinalized && !stoppingToken.IsCancellationRequested)
            {
                currentBatch.Clear();
                lock (state.SyncRoot)
                {
                    if (state.PendingFlushes.Count == 0)
                    {
                        state.IsFlushLoopScheduled = false;
                        return;
                    }

                    // Coalesce all accumulated turns up to any Terminal boundary into ONE AppendBlock!
                    // U08: Keep bytes/blocks reserved in PendingEstimatedBytes/Blocks until AppendBytesAsync commits!
                    while (state.PendingFlushes.Count > 0)
                    {
                        PendingFlushRecord item = state.PendingFlushes.Dequeue();
                        currentBatch.Add(item);
                        if (item.IsTerminal)
                        {
                            break;
                        }
                    }
                }

                bool terminalCommitted = await this.PersistCoalescedFlushesLockedAsync(state, currentBatch, stoppingToken)
                    .ConfigureAwait(false);
                state.SignalFlushProgress();

                // T03: Stop immediately after any terminal commit (including limit-exceeded Failed!) so subsequent
                // queued speculative flushes are NEVER appended after a terminal ExecutionCompletedEvent.
                if (terminalCommitted)
                {
                    List<TaskCompletionSource> postTerminalWaiters = [];
                    lock (state.SyncRoot)
                    {
                        state.IsFlushLoopScheduled = false;
                        while (state.PendingFlushes.Count > 0)
                        {
                            PendingFlushRecord leftover = state.PendingFlushes.Dequeue();
                            postTerminalWaiters.AddRange(leftover.Waiters);
                        }

                        state.PendingEstimatedBytes = 0;
                        state.PendingEstimatedBlocks = 0;
                    }

                    CompleteWaiters(postTerminalWaiters);
                    return;
                }
            }

            // Stopping or fenced: settle any remaining queued flush waiters cleanly.
            List<TaskCompletionSource> remainingWaiters = [];
            lock (state.SyncRoot)
            {
                state.IsFlushLoopScheduled = false;
                while (state.PendingFlushes.Count > 0)
                {
                    PendingFlushRecord item = state.PendingFlushes.Dequeue();
                    remainingWaiters.AddRange(item.Waiters);
                }

                state.PendingEstimatedBytes = 0;
                state.PendingEstimatedBlocks = 0;
            }

            if (state.IsTerminalFinalized)
            {
                CompleteWaiters(remainingWaiters);
            }
            else
            {
                Exception stopEx = state.IsFenced
                    ? new BlobLeaseFencedException($"Instance '{state.InstanceId}' was fenced.")
                    : new OperationCanceledException("Worker is stopping before flush completed.");
                FailWaiters(remainingWaiters, stopEx);
            }
        }
        catch (BlobLeaseFencedException fencedEx)
        {
            this.logger.LogWarning(
                fencedEx,
                "Orchestration '{InstanceId}' was fenced during background flush; stopping local instance.",
                state.InstanceId);
            await this.FenceAndScheduleRecoveryIfPartitionOwnedAsync(state).ConfigureAwait(false);
            FailFlushRecords(currentBatch, fencedEx);
            lock (state.SyncRoot)
            {
                state.IsFlushLoopScheduled = false;
            }
        }
        catch (Exception ex)
        {
            this.logger.LogError(
                ex,
                "Storage error flushing turns for instance '{InstanceId}'; fencing for partition recovery.",
                state.InstanceId);
            await this.FenceAndScheduleRecoveryAsync(state).ConfigureAwait(false);
            FailFlushRecords(currentBatch, ex);
            lock (state.SyncRoot)
            {
                state.IsFlushLoopScheduled = false;
            }
        }
        finally
        {
            state.IsFlushInFlight = false;
            state.SignalFlushProgress();
            try
            {
                state.FlushGate.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    async Task<bool> PersistCoalescedFlushesLockedAsync(
        ActiveInstanceState state,
        List<PendingFlushRecord> records,
        CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return false;
        }

        // Verify partition lease is still held and unexpired at the expected epoch before writing to storage (R05).
        // (Do not require partition.IsReady here because startup recovery legitimately flushes recovered turns before MarkReady.)
        if (!this.ownedPartitions.TryGetValue(state.PartitionId, out OwnedPartitionState? partition)
            || partition.IsFenced
            || this.UtcNow() >= partition.LeaseExpiresAtUtc
            || partition.Epoch != state.PartitionEpoch)
        {
            throw new BlobLeaseFencedException($"Partition {state.PartitionId} ownership expired before flushing '{state.InstanceId}'.");
        }

        PendingFlushRecord lastRecord = records[^1];
        List<TaskCompletionSource> allWaiters = [];
        List<OutboxMessageRecord> allOutbox = [];
        bool anyMetadataSync = false;
        bool anyCustomStatusUpdate = false;
        string? latestCustomStatus = null;

        ReadOnlyMemory<byte> encodedPayload;
        if (records.Count == 1)
        {
            encodedPayload = records[0].SerializedBytes;
            allWaiters.AddRange(records[0].Waiters);
            allOutbox.AddRange(records[0].OutboxMessages);
            anyMetadataSync = records[0].RequireMetadataSync;
            if (records[0].HasCustomStatusUpdate)
            {
                anyCustomStatusUpdate = true;
                latestCustomStatus = records[0].SerializedCustomStatus;
            }
        }
        else
        {
            int totalLength = 0;
            foreach (PendingFlushRecord rec in records)
            {
                totalLength += rec.SerializedBytes.Length;
            }

            byte[] combined = new byte[totalLength];
            int offset = 0;
            foreach (PendingFlushRecord rec in records)
            {
                rec.SerializedBytes.Span.CopyTo(combined.AsSpan(offset));
                offset += rec.SerializedBytes.Length;
                allWaiters.AddRange(rec.Waiters);
                allOutbox.AddRange(rec.OutboxMessages);
                if (rec.RequireMetadataSync)
                {
                    anyMetadataSync = true;
                }

                if (rec.HasCustomStatusUpdate)
                {
                    anyCustomStatusUpdate = true;
                    latestCustomStatus = rec.SerializedCustomStatus;
                }
            }

            encodedPayload = combined;
        }

        // Belt-and-suspenders check in case coalesced batches cross the Append Blob block or history byte safety margin.
        int chunksNeeded = Math.Max(1, (encodedPayload.Length + this.options.MaxAppendBlockSizeBytes - 1) / this.options.MaxAppendBlockSizeBytes);
        int usableBlockLimit = Math.Max(2, this.options.MaxAppendBlobBlocks - ReservedTerminalBlocks);
        long usableByteLimit = Math.Max(16 * 1024L, this.options.MaxHistoryBlobSizeBytes - ReservedTerminalHistoryBytes);

        bool blockLimitExceeded = state.CommittedBlockCount + chunksNeeded > usableBlockLimit;
        bool sizeLimitExceeded = state.AppendOffset + encodedPayload.Length > usableByteLimit;

        bool isTerminal = lastRecord.IsTerminal;
        OrchestrationRuntimeStatus persistedStatus = lastRecord.StatusAfterTurn;
        DateTimeOffset commitTime = lastRecord.CommitTime;
        string? persistedOutput = lastRecord.SerializedOutput;
        TaskFailureDetails? persistedFailure = lastRecord.FailureDetails;

        HistoryLogBatch? replacementFailureBatch = null;
        if (blockLimitExceeded || sizeLimitExceeded)
        {
            (HistoryLogBatch compactFailureBatch, ReadOnlyMemory<byte> failureBytes, TaskFailureDetails limitFailure, List<OutboxMessageRecord> failureOutbox)
                = this.BuildLimitExceededFailureBatch(
                    state,
                    commitTime,
                    blockLimitExceeded,
                    projectedBlocks: state.CommittedBlockCount + chunksNeeded,
                    projectedBytes: state.AppendOffset + encodedPayload.Length,
                    usableBlockLimit,
                    includeMinimalStartEvent: state.AppendOffset == 0);

            replacementFailureBatch = compactFailureBatch;
            allOutbox = failureOutbox;
            encodedPayload = failureBytes;
            isTerminal = true;
            persistedStatus = OrchestrationRuntimeStatus.Failed;
            persistedOutput = limitFailure.ErrorMessage;
            persistedFailure = limitFailure;
            state.Status = OrchestrationRuntimeStatus.Failed;
            state.SerializedOutput = limitFailure.ErrorMessage;
            state.FailureDetails = limitFailure;
            state.LastUpdatedAt = commitTime;
        }

        long batchEstimatedBytes = 0;
        int batchEstimatedBlocks = 0;
        int batchEventCount = 0;
        foreach (PendingFlushRecord rec in records)
        {
            batchEstimatedBytes += rec.SerializedBytes.Length;
            batchEstimatedBlocks += rec.EstimatedBlocks;
            if (!rec.Batch.IsUnprocessedInput)
            {
                batchEventCount += rec.Batch.Events.Count;
            }
        }

        // Linearization point: commit atomically under ETag + append-offset guard.
        BlobWriteResult appendResult = await this.store.AppendBytesAsync(
            state.InstanceBlobName,
            encodedPayload,
            state.ETag,
            state.AppendOffset,
            this.options.MaxAppendBlockSizeBytes,
            cancellationToken).ConfigureAwait(false);

        // U08, U16 & V11: Atomically advance committed offset/blocks/history count AND align History on failure replacement.
        lock (state.SyncRoot)
        {
            state.ETag = appendResult.ETag;
            state.AppendOffset = appendResult.ContentLength;
            state.CommittedBlockCount = appendResult.CommittedBlockCount;
            state.PendingEstimatedBytes = Math.Max(0, state.PendingEstimatedBytes - batchEstimatedBytes);
            state.PendingEstimatedBlocks = Math.Max(0, state.PendingEstimatedBlocks - batchEstimatedBlocks);
            if (replacementFailureBatch is not null)
            {
                if (state.CommittedHistoryCount < state.History.Count)
                {
                    state.History.RemoveRange(state.CommittedHistoryCount, state.History.Count - state.CommittedHistoryCount);
                }

                state.History.AddRange(replacementFailureBatch.Events);
                state.CommittedHistoryCount = state.History.Count;
            }
            else
            {
                state.CommittedHistoryCount += batchEventCount;
            }
        }

        state.CommittedLastUpdatedAt = commitTime;
        if (anyCustomStatusUpdate)
        {
            state.CommittedCustomStatus = latestCustomStatus;
        }

        // Register all committed outbox messages for durable delivery (tracked until uploaded and acknowledged).
        foreach (OutboxMessageRecord msg in allOutbox)
        {
            state.UndeliveredOutbox[msg.MessageId] = msg;
        }

        // Case A: Terminal flush — flush outbox FIRST (U03), update final metadata, delete ONLY this execution's
        // active marker, remove from activeInstances, and publish CommittedStatus + CompletedTcs.
        if (isTerminal)
        {
            await this.FinalizeTerminalInstanceLockedAsync(state, persistedStatus, commitTime, cancellationToken)
                .ConfigureAwait(false);
            state.CommittedStatus = persistedStatus;
            state.CommittedOutput = persistedOutput;
            state.CommittedFailureDetails = persistedFailure;
            state.MarkTerminalFinalized();
            CompleteWaiters(allWaiters);
            state.StartedTcs.TrySetResult();
            state.CompletedTcs.TrySetResult();
            return true;
        }

        // Case B: Non-terminal flush — publish durable CommittedStatus, sync metadata if status changed,
        // release client/inbox waiters, and trigger the serialized per-instance outbox delivery loop (U11).
        state.CommittedStatus = persistedStatus;
        if (persistedStatus != OrchestrationRuntimeStatus.Pending)
        {
            state.StartedTcs.TrySetResult();
        }

        if (anyMetadataSync)
        {
            Dictionary<string, string> updatedMetadata = BlobNaming.CreateBlobMetadata(
                state.InstanceId,
                state.Name,
                state.Version,
                state.ExecutionId,
                persistedStatus,
                state.CreatedAt,
                commitTime,
                state.Tags,
                state.PartitionEpoch);
            string newETag = await this.store.SetMetadataAsync(
                state.InstanceBlobName,
                updatedMetadata,
                leaseId: null,
                expectedETag: state.ETag,
                cancellationToken).ConfigureAwait(false);
            state.ETag = newETag;
        }

        CompleteWaiters(allWaiters);

        if (allOutbox.Count > 0)
        {
            this.TriggerOutboxDeliveryLoop(state);
        }

        return false;
    }

    async Task FinalizeTerminalInstanceLockedAsync(
        ActiveInstanceState state,
        OrchestrationRuntimeStatus finalStatus,
        DateTimeOffset commitTime,
        CancellationToken cancellationToken)
    {
        // U03: Guarantee ALL undelivered outbox messages are durably written to target inboxes BEFORE
        // marking blob metadata terminal so a concurrent PurgeInstanceAsync can NEVER erase undelivered outbox messages!
        await this.FlushUndeliveredOutboxAsync(state, cancellationToken).ConfigureAwait(false);

        DateTimeOffset? expiresAt = this.ComputeExpiresAt(finalStatus, commitTime);
        Dictionary<string, string> finalMetadata = BlobNaming.CreateBlobMetadata(
            state.InstanceId,
            state.Name,
            state.Version,
            state.ExecutionId,
            finalStatus,
            state.CreatedAt,
            commitTime,
            state.Tags,
            state.PartitionEpoch,
            expiresAt);

        string newETag = await this.store.SetMetadataAsync(
            state.InstanceBlobName,
            finalMetadata,
            leaseId: null,
            expectedETag: state.ETag,
            cancellationToken).ConfigureAwait(false);
        state.ETag = newETag;

        // Delete ONLY this execution's active marker (per-execution path + ETag guard).
        await this.store.DeleteBlobIfExistsAsync(
            state.ActiveBlobName,
            leaseId: null,
            expectedETag: state.ActiveBlobETag,
            cancellationToken).ConfigureAwait(false);

        if (expiresAt is { } expireAtUtc)
        {
            this.TryEnqueueForAutoPurge(state.InstanceBlobName, newETag, expireAtUtc);
        }

        this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(state.InstanceId, state));
        state.CancelScheduledTimers();

        // T03: Never block on TurnGate from FlushGate (strict lock order TurnGate -> FlushGate); dispose ExtendedSession
        // immediately only if TurnGate is free, otherwise DrainInstanceTurnsAsync disposes it on exit.
        if (state.TurnGate.Wait(0, CancellationToken.None))
        {
            try
            {
                await state.DisposeExtendedSessionAsync().ConfigureAwait(false);
            }
            finally
            {
                state.TurnGate.Release();
            }
        }
    }

    /// <summary>
    /// Ensures at most one serialized background outbox delivery loop runs per instance so pipelined flushes
    /// and retries never deliver later outbox messages ahead of an earlier undelivered message (U11).
    /// </summary>
    void TriggerOutboxDeliveryLoop(ActiveInstanceState state)
    {
        lock (state.SyncRoot)
        {
            if (state.IsFenced || state.IsOutboxLoopScheduled || state.UndeliveredOutbox.IsEmpty)
            {
                return;
            }

            state.IsOutboxLoopScheduled = true;
        }

        _ = Task.Run(() => this.DrainOutboxSerializedAsync(state), CancellationToken.None);
    }

    async Task DrainOutboxSerializedAsync(ActiveInstanceState state)
    {
        CancellationToken stoppingToken = this.workerCts?.Token ?? this.disposeCts.Token;
        try
        {
            while (!state.IsFenced && !stoppingToken.IsCancellationRequested)
            {
                KeyValuePair<string, OutboxMessageRecord>[] ordered = state.UndeliveredOutbox.ToArray();
                if (ordered.Length == 0)
                {
                    lock (state.SyncRoot)
                    {
                        if (state.UndeliveredOutbox.IsEmpty)
                        {
                            state.IsOutboxLoopScheduled = false;
                            return;
                        }
                    }

                    continue;
                }

                Array.Sort(ordered, static (a, b) => CompareOutboxMessages(a.Value, b.Value));
                bool stoppedOnFailure = false;

                foreach (KeyValuePair<string, OutboxMessageRecord> pair in ordered)
                {
                    bool delivered = false;
                    for (int attempt = 0; attempt < 3 && !stoppingToken.IsCancellationRequested && !state.IsFenced; attempt++)
                    {
                        try
                        {
                            await this.DeliverOutboxMessageAsync(pair.Value, stoppingToken).ConfigureAwait(false);
                            if (state.UndeliveredOutbox.TryRemove(pair.Key, out _))
                            {
                                state.PendingOutboxAcks.Enqueue(pair.Key);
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
                                "Transient error delivering outbox message '{MessageId}' (attempt {Attempt}/3); will retry.",
                                pair.Key,
                                attempt + 1);
                            if (attempt < 2)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), stoppingToken).ConfigureAwait(false);
                            }
                        }
                    }

                    if (!delivered)
                    {
                        // U11: Do NOT skip ahead past an undelivered earlier message; leave remaining messages for the retry loop.
                        stoppedOnFailure = true;
                        break;
                    }
                }

                if (stoppedOnFailure)
                {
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

    async Task FlushUndeliveredOutboxAsync(ActiveInstanceState state, CancellationToken cancellationToken)
    {
        // W05: Sort by frozen timestamp first, then deterministic MessageId so cross-generation uploads stay chronological.
        KeyValuePair<string, OutboxMessageRecord>[] ordered = state.UndeliveredOutbox.ToArray();
        Array.Sort(ordered, static (a, b) => CompareOutboxMessages(a.Value, b.Value));

        foreach (KeyValuePair<string, OutboxMessageRecord> pair in ordered)
        {
            await this.DeliverOutboxMessageAsync(pair.Value, cancellationToken).ConfigureAwait(false);
            if (state.UndeliveredOutbox.TryRemove(pair.Key, out _))
            {
                state.PendingOutboxAcks.Enqueue(pair.Key);
            }
        }
    }

    static int CompareOutboxMessages(OutboxMessageRecord a, OutboxMessageRecord b)
    {
        long aTicks = (a.Event?.Timestamp ?? a.StartEvent?.Timestamp ?? DateTimeOffset.MinValue).UtcTicks;
        long bTicks = (b.Event?.Timestamp ?? b.StartEvent?.Timestamp ?? DateTimeOffset.MinValue).UtcTicks;
        int cmp = aTicks.CompareTo(bTicks);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.MessageId, b.MessageId);
    }

    async Task FenceAndScheduleRecoveryIfPartitionOwnedAsync(ActiveInstanceState state)
    {
        if (this.TryGetOwnedReadyPartition(state.PartitionId, out _))
        {
            await this.FenceAndScheduleRecoveryAsync(state).ConfigureAwait(false);
        }
        else
        {
            await this.FenceInstanceAsync(state).ConfigureAwait(false);
        }
    }

    async Task ReloadEvictedInstanceLockedAsync(ActiveInstanceState state, CancellationToken cancellationToken)
    {
        // R05: Verify partition lease is still held at the expected epoch before reloading, and require exact ETag match
        // so a zombie worker can NEVER adopt a newer partition owner's ETag!
        if (!this.ownedPartitions.TryGetValue(state.PartitionId, out OwnedPartitionState? partition)
            || partition.IsFenced
            || this.UtcNow() >= partition.LeaseExpiresAtUtc
            || partition.Epoch != state.PartitionEpoch)
        {
            throw new BlobLeaseFencedException($"Partition {state.PartitionId} ownership changed while '{state.InstanceId}' was evicted.");
        }

        BlobDownloadData? download = await this.store
            .DownloadAsync(state.InstanceBlobName, this.options.MaxHistoryBlobSizeBytes, cancellationToken)
            .ConfigureAwait(false);
        if (download is null)
        {
            throw new BlobLeaseFencedException($"Evicted instance blob '{state.InstanceBlobName}' no longer exists.");
        }

        long blobEpoch = BlobNaming.ReadEpoch(download.Metadata);
        if (blobEpoch > state.PartitionEpoch
            || !string.Equals(download.ETag, state.ETag, StringComparison.Ordinal))
        {
            throw new BlobLeaseFencedException(
                $"Evicted instance '{state.InstanceId}' was modified or taken over (expected ETag '{state.ETag}', actual '{download.ETag}', epoch {blobEpoch} vs {state.PartitionEpoch}).");
        }

        IReadOnlyList<HistoryLogBatch> batches = this.serializer.Deserialize(download.Content, out _);
        ReconstructedLogState reconstructed = ReconstructFromBatches(batches);

        state.History.Clear();
        state.History.AddRange(reconstructed.CommittedEvents);
        state.CommittedHistoryCount = reconstructed.CommittedEvents.Count;
        state.AppendOffset = download.ContentLength;
        state.CommittedBlockCount = download.CommittedBlockCount;
        state.SerializedCustomStatus = reconstructed.CustomStatus;
        state.CommittedCustomStatus = reconstructed.CustomStatus;
        // V07: Merge ContinueAsNew marker-carried dedupe IDs with reconstructed history IDs (zero extra HTTP calls).
        IEnumerable<string> mergedIds = state.CarriedProcessedMessageIds is { Count: > 0 } carriedIds
            ? carriedIds.Concat(reconstructed.ProcessedMessageIds)
            : reconstructed.ProcessedMessageIds;
        state.ResetProcessedMessageIds(mergedIds);

        if (reconstructed.ExecutionCompleted is { } completed)
        {
            state.Status = completed.OrchestrationStatus;
            state.SerializedOutput = completed.Result;
            state.FailureDetails = completed.FailureDetails;
        }
        else if (reconstructed.IsSuspended)
        {
            state.Status = OrchestrationRuntimeStatus.Suspended;
        }

        state.IsEvicted = false;
    }

    async Task DeliverOutboxMessagesAsync(
        IReadOnlyList<OutboxMessageRecord> messages,
        CancellationToken cancellationToken)
    {
        foreach (OutboxMessageRecord msg in messages)
        {
            await this.DeliverOutboxMessageAsync(msg, cancellationToken).ConfigureAwait(false);
        }
    }

    async Task DeliverOutboxMessageAsync(OutboxMessageRecord msg, CancellationToken cancellationToken)
    {
        int targetPartition = BlobNaming.GetPartitionId(msg.TargetInstanceId, this.options.PartitionCount);
        DateTimeOffset frozenTimestamp = msg.Event?.Timestamp ?? msg.StartEvent?.Timestamp ?? this.UtcNow();
        string inboxBlobName = BlobNaming.DeterministicInboxBlobName(targetPartition, frozenTimestamp, msg.MessageId);

        InboxMessagePayload payload = new(
            MessageId: msg.MessageId,
            Kind: msg.Kind,
            TargetInstanceId: msg.TargetInstanceId,
            TargetExecutionId: msg.TargetExecutionId,
            Event: msg.Event,
            StartEvent: msg.StartEvent,
            Recursive: msg.Recursive);

        await this.store.UploadBlockBlobAsync(
            inboxBlobName,
            NdjsonHistoryLogSerializer.SerializeInboxMessage(payload),
            metadata: null,
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);

        if (this.TryGetOwnedReadyPartition(targetPartition, out _))
        {
            this.WakeInboxPoller();
        }
    }

    static OutboxMessageRecord CreateSubOrchestrationCompletionOutbox(
        string sourceInstanceId,
        string sourceExecutionId,
        string parentInstanceId,
        string? parentExecutionId,
        int taskScheduledId,
        OrchestrationRuntimeStatus status,
        string? output,
        TaskFailureDetails? failure)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HistoryEvent completionEvent = status == OrchestrationRuntimeStatus.Completed
            ? new SubOrchestrationInstanceCompletedEvent(-1, now, taskScheduledId, output)
            : new SubOrchestrationInstanceFailedEvent(
                -1,
                now,
                taskScheduledId,
                failure ?? new TaskFailureDetails(
                    "SubOrchestrationFailed",
                    $"Sub-orchestration '{sourceInstanceId}' ended with status '{status}'.",
                    StackTrace: null,
                    InnerFailure: null,
                    Properties: null));

        return new OutboxMessageRecord(
            MessageId: $"{sourceExecutionId}-subdone-{taskScheduledId:D10}",
            Kind: MessageKinds.SubOrchestrationCompletion,
            TargetInstanceId: parentInstanceId,
            TargetExecutionId: parentExecutionId,
            Event: completionEvent);
    }

    void DispatchLocalEffects(ActiveInstanceState state, List<Func<Task>> localEffects)
    {
        foreach (Func<Task> effect in localEffects)
        {
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await effect().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        this.logger.LogError(
                            ex,
                            "Unhandled error running local effect for instance '{InstanceId}'.",
                            state.InstanceId);
                    }
                },
                CancellationToken.None);
        }
    }

    static void FailFlushRecords(List<PendingFlushRecord> records, Exception ex)
    {
        foreach (PendingFlushRecord rec in records)
        {
            FailWaiters(rec.Waiters, ex);
        }
    }

    static async Task<OrchestrationExecutionResult> RunOrchestrationTurnAsync(
        WorkerRuntimeContext runtime,
        ActiveInstanceState state,
        IReadOnlyList<HistoryEvent> newEvents)
    {
        if (state.ExtendedSession is { } session)
        {
            return session.Executor.ExecuteNewEvents(newEvents);
        }

        OrchestrationRuntimeState runtimeState = new(state.History);
        foreach (HistoryEvent newEvent in newEvents)
        {
            runtimeState.AddEvent(newEvent);
        }

        if (!runtimeState.IsValid)
        {
            throw new InvalidOperationException($"Orchestration '{state.InstanceId}' history is missing ExecutionStartedEvent.");
        }

        TaskName taskName = new(runtimeState.Name);
        TaskVersion requestedVersion = string.IsNullOrWhiteSpace(runtimeState.Version)
            ? default
            : new TaskVersion(runtimeState.Version);

        AsyncServiceScope scope = runtime.Services.CreateAsyncScope();
        bool found = runtime.Factory.TryCreateOrchestrator(
            taskName,
            requestedVersion,
            scope.ServiceProvider,
            out ITaskOrchestrator? orchestrator);

        if (!found || orchestrator is null)
        {
            await scope.DisposeAsync().ConfigureAwait(false);
            string versionText = requestedVersion.Version;
            TaskFailureDetails failureDetails = new(
                ErrorType: "OrchestratorTaskNotFound",
                ErrorMessage: string.IsNullOrEmpty(versionText)
                    ? $"No orchestrator task named '{taskName}' was found."
                    : $"No orchestrator task named '{taskName}' with version '{versionText}' was found.",
                StackTrace: null,
                InnerFailure: null,
                Properties: null,
                IsNonRetriable: true);

            return new OrchestrationExecutionResult(
                Actions:
                [
                    new CompleteOrchestrationAction(
                        Id: 0,
                        OrchestrationStatus: OrchestrationRuntimeStatus.Failed,
                        Result: failureDetails.ErrorMessage,
                        FailureDetails: failureDetails),
                ],
                IsCompleted: true);
        }

        TaskOrchestrationExecutor executor = new(
            runtimeState,
            orchestrator,
            runtime.WorkerOptions,
            runtime.LoggerFactory,
            properties: null,
            runtime.ExceptionPropertiesProvider);

        OrchestrationExecutionResult result = executor.Execute();

        if (!executor.IsCompleted)
        {
            state.ExtendedSession = new ExtendedSessionHolder(scope, executor);
        }
        else
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }

        return result;
    }

    async Task DispatchActivityAsync(
        WorkerRuntimeContext runtime,
        ActiveInstanceState state,
        ActivityExecutionRequest request)
    {
        CancellationToken stoppingToken = this.workerCts?.Token ?? this.disposeCts.Token;
        if (state.IsFenced || stoppingToken.IsCancellationRequested)
        {
            return;
        }

        state.IncrementInFlightActivities();
        try
        {
            try
            {
                await this.activityConcurrency.WaitAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            ActivityExecutionResult activityResult;
            try
            {
                activityResult = await ExecuteActivityCoreAsync(runtime, request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                IDictionary<string, object?>? properties = runtime.ExceptionPropertiesProvider?.GetExceptionProperties(ex);
                activityResult = new ActivityExecutionResult(
                    FailureDetails: TaskFailureDetails.FromException(ex, properties));
            }
            finally
            {
                this.activityConcurrency.Release();
            }

            lock (state.SyncRoot)
            {
                if (state.IsFenced
                    || IsTerminal(state.Status)
                    || !string.Equals(state.ExecutionId, request.OrchestrationInstance.ExecutionId, StringComparison.Ordinal))
                {
                    return;
                }

                DateTimeOffset now = this.UtcNow();
                HistoryEvent responseEvent = activityResult.FailureDetails is not null
                    ? new TaskFailedEvent(-1, now, request.TaskId, activityResult.FailureDetails)
                    : new TaskCompletedEvent(-1, now, request.TaskId, activityResult.Result);

                state.Inbox.Enqueue(new PendingInboxItem(responseEvent));
            }

            this.TriggerTurnLoop(state);
        }
        finally
        {
            state.DecrementInFlightActivities();
        }
    }

    static async Task<ActivityExecutionResult> ExecuteActivityCoreAsync(
        WorkerRuntimeContext runtime,
        ActivityExecutionRequest request)
    {
        TaskName taskName = new(request.Name);
        TaskVersion requestedVersion = string.IsNullOrWhiteSpace(request.Version)
            ? default
            : new TaskVersion(request.Version);

        await using AsyncServiceScope scope = runtime.Services.CreateAsyncScope();
        bool found = runtime.Factory.TryCreateActivity(
            taskName,
            requestedVersion,
            scope.ServiceProvider,
            out ITaskActivity? activity);

        if (!found || activity is null)
        {
            string versionText = requestedVersion.Version;
            TaskFailureDetails failureDetails = new(
                ErrorType: "ActivityTaskNotFound",
                ErrorMessage: string.IsNullOrEmpty(versionText)
                    ? $"No activity task named '{taskName}' was found."
                    : $"No activity task named '{taskName}' with version '{versionText}' was found.",
                StackTrace: null,
                InnerFailure: null,
                Properties: null,
                IsNonRetriable: true);

            return new ActivityExecutionResult(FailureDetails: failureDetails);
        }

        TaskActivityExecutor executor = new(
            runtime.WorkerOptions.DataConverter,
            runtime.LoggerFactory,
            runtime.ExceptionPropertiesProvider);

        return await executor.ExecuteAsync(request, activity).ConfigureAwait(false);
    }

    void ScheduleDurableTimer(
        ActiveInstanceState state,
        string executionId,
        int timerId,
        DateTimeOffset fireAt)
    {
        TimeSpan delay = fireAt - this.UtcNow();
        if (delay <= TimeSpan.Zero)
        {
            this.FireDurableTimer(state, executionId, timerId, fireAt);
            return;
        }

        // TimeProvider timers cap dueTime at ~49 days (uint.MaxValue - 1 ms); chunk longer delays safely.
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

                if (fireAt > this.UtcNow())
                {
                    this.ScheduleDurableTimer(state, executionId, timerId, fireAt);
                }
                else
                {
                    this.FireDurableTimer(state, executionId, timerId, fireAt);
                }
            },
            state: null,
            dueTime: nextDue,
            period: Timeout.InfiniteTimeSpan);

        state.TrackTimer(timerRef);
    }

    void FireDurableTimer(
        ActiveInstanceState state,
        string executionId,
        int timerId,
        DateTimeOffset fireAt)
    {
        lock (state.SyncRoot)
        {
            if (state.IsFenced
                || IsTerminal(state.Status)
                || !string.Equals(state.ExecutionId, executionId, StringComparison.Ordinal))
            {
                return;
            }

            state.Inbox.Enqueue(new PendingInboxItem(new TimerFiredEvent(-1, this.UtcNow(), fireAt, timerId)));
        }

        this.TriggerTurnLoop(state);
    }

    static bool HasSubOrchestrationCompletion(ActiveInstanceState state, int taskScheduledId)
    {
        foreach (HistoryEvent ev in state.History)
        {
            if ((ev is SubOrchestrationInstanceCompletedEvent c && c.TaskScheduledId == taskScheduledId)
                || (ev is SubOrchestrationInstanceFailedEvent f && f.TaskScheduledId == taskScheduledId))
            {
                return true;
            }
        }

        foreach (PendingInboxItem item in state.Inbox)
        {
            if ((item.Event is SubOrchestrationInstanceCompletedEvent c && c.TaskScheduledId == taskScheduledId)
                || (item.Event is SubOrchestrationInstanceFailedEvent f && f.TaskScheduledId == taskScheduledId))
            {
                return true;
            }
        }

        return false;
    }

    static void CompleteWaiters(List<PendingInboxItem> items)
    {
        foreach (PendingInboxItem item in items)
        {
            item.CommitTcs?.TrySetResult();
        }
    }

    static void CompleteWaiters(List<TaskCompletionSource> waiters)
    {
        foreach (TaskCompletionSource waiter in waiters)
        {
            waiter.TrySetResult();
        }
    }

    static void FailWaiters(List<PendingInboxItem> items, Exception exception)
    {
        foreach (PendingInboxItem item in items)
        {
            item.CommitTcs?.TrySetException(exception);
        }
    }

    static void FailWaiters(List<TaskCompletionSource> waiters, Exception exception)
    {
        foreach (TaskCompletionSource waiter in waiters)
        {
            waiter.TrySetException(exception);
        }
    }
}
