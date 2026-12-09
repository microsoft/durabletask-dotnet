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
                lock (state.SyncRoot)
                {
                    state.IsTurnLoopScheduled = false;
                    while (state.Inbox.Count > 0)
                    {
                        PendingInboxItem item = state.Inbox.Dequeue();
                        if (item.CommitTcs is not null)
                        {
                            remainingWaiters.Add(item.CommitTcs);
                        }
                    }
                }

                foreach (TaskCompletionSource waiter in remainingWaiters)
                {
                    if (state.IsFenced)
                    {
                        waiter.TrySetException(new BlobLeaseFencedException($"Instance '{state.InstanceId}' lost its lease."));
                    }
                    else
                    {
                        waiter.TrySetResult();
                    }
                }

                return;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Unhandled error draining turns for instance '{InstanceId}'.", state.InstanceId);
                lock (state.SyncRoot)
                {
                    state.IsTurnLoopScheduled = false;
                }

                return;
            }
            finally
            {
                state.TurnGate.Release();
            }
        }
    }

    /// <summary>
    /// Executes one coalesced orchestration turn and commits all incoming events + resulting decisions in a single
    /// <c>AppendBlock</c> operation (or resets the append blob under lease on <c>ContinueAsNew</c>).
    /// Caller must hold <see cref="ActiveInstanceState.TurnGate"/>.
    /// </summary>
    async Task ExecuteAndCommitTurnLockedAsync(
        ActiveInstanceState state,
        List<PendingInboxItem> inboxItems,
        CancellationToken cancellationToken)
    {
        WorkerRuntimeContext? runtime = Volatile.Read(ref this.workerContext);
        if (runtime is null || state.IsFenced || string.IsNullOrEmpty(state.LeaseId))
        {
            FailWaiters(inboxItems, new InvalidOperationException("Worker is not running or instance lease was lost."));
            return;
        }

        if (IsTerminal(state.Status))
        {
            CompleteWaiters(inboxItems);
            return;
        }

        await this.orchestrationConcurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<Func<Task>> postCommitEffects = [];
        bool metadataSyncRequired = false;

        try
        {
            DateTimeOffset turnStart = this.UtcNow();
            List<HistoryEvent> newEvents = new(inboxItems.Count + 1)
            {
                new OrchestratorStartedEvent(-1, turnStart),
            };

            bool sawSuspend = false;
            bool sawResume = false;
            foreach (PendingInboxItem item in inboxItems)
            {
                if (item.RequireMetadataSync)
                {
                    metadataSyncRequired = true;
                }

                if (item.Event is ExecutionSuspendedEvent)
                {
                    sawSuspend = true;
                }
                else if (item.Event is ExecutionResumedEvent)
                {
                    sawResume = true;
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

            OrchestrationRuntimeStatus previousStatus = state.Status;
            OrchestrationRuntimeStatus nextStatus = previousStatus == OrchestrationRuntimeStatus.Pending
                ? OrchestrationRuntimeStatus.Running
                : previousStatus;

            if (sawSuspend && !IsTerminal(nextStatus))
            {
                nextStatus = OrchestrationRuntimeStatus.Suspended;
            }

            if (sawResume && nextStatus == OrchestrationRuntimeStatus.Suspended)
            {
                nextStatus = OrchestrationRuntimeStatus.Running;
            }

            CompleteOrchestrationAction? continueAsNewAction = null;
            CompleteOrchestrationAction? terminalAction = null;
            List<string> newChildren = [];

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
                        postCommitEffects.Add(() => this.DispatchActivityAsync(runtime, state, actReq));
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

                        postCommitEffects.Add(() => this.CreateSubOrchestrationPostCommitAsync(
                            subOrch,
                            parentInfo));
                        break;

                    case CreateTimerAction createTimer:
                        batchEvents.Add(new TimerCreatedEvent(createTimer.Id, commitTime, createTimer.FireAt));
                        string timerExecId = state.ExecutionId;
                        int timerId = createTimer.Id;
                        DateTimeOffset fireAt = createTimer.FireAt;
                        postCommitEffects.Add(() =>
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
                        postCommitEffects.Add(() => this.RaiseEventCoreAsync(
                            sendEvent.Instance.InstanceId,
                            sendEvent.EventName,
                            sendEvent.EventData,
                            CancellationToken.None));
                        break;

                    case TerminateOrchestrationAction terminateAction:
                        postCommitEffects.Add(() => this.TerminateInstanceCoreAsync(
                            terminateAction.InstanceId,
                            terminateAction.Reason,
                            terminateAction.Recurse,
                            CancellationToken.None));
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

            batchEvents.Add(new OrchestratorCompletedEvent(-1, commitTime));

            // Handle ContinueAsNew by resetting the append blob under the active lease (resets Azure's 50,000-block limit).
            if (continueAsNewAction is not null)
            {
                await this.CommitContinueAsNewLockedAsync(
                    runtime,
                    state,
                    continueAsNewAction,
                    commitTime,
                    cancellationToken).ConfigureAwait(false);
                CompleteWaiters(inboxItems);
                return;
            }

            bool customStatusChanged = !string.Equals(state.SerializedCustomStatus, result.CustomStatus, StringComparison.Ordinal);
            HistoryLogBatch logBatch = new(
                batchEvents,
                CustomStatus: customStatusChanged ? result.CustomStatus : null,
                HasCustomStatusUpdate: customStatusChanged);

            ReadOnlyMemory<byte> encodedBatch = this.serializer.Serialize(logBatch);
            string leaseId = state.LeaseId!;

            // Linearization point: commit the coalesced turn batch atomically under active lease + append-offset guard.
            long nextOffset = await this.store.AppendBytesAsync(
                state.InstanceBlobName,
                encodedBatch,
                leaseId,
                state.AppendOffset,
                this.options.MaxAppendBlockSizeBytes,
                cancellationToken).ConfigureAwait(false);

            // Commit succeeded: update authoritative in-memory state.
            state.AppendOffset = nextOffset;
            state.History.AddRange(batchEvents);
            foreach (string childId in newChildren)
            {
                state.ChildInstanceIds.Add(childId);
            }

            if (customStatusChanged)
            {
                state.SerializedCustomStatus = result.CustomStatus;
            }

            state.Status = nextStatus;
            state.LastUpdatedAt = commitTime;

            if (terminalAction is not null)
            {
                state.SerializedOutput = terminalAction.Result;
                state.FailureDetails = terminalAction.FailureDetails;
            }

            if (nextStatus != OrchestrationRuntimeStatus.Pending)
            {
                state.StartedTcs.TrySetResult();
            }

            if (IsTerminal(nextStatus))
            {
                await this.FinalizeTerminalInstanceLockedAsync(state, leaseId, cancellationToken).ConfigureAwait(false);
                CompleteWaiters(inboxItems);
                state.CompletedTcs.TrySetResult();

                if (state.ParentInstance is { OrchestrationInstance: { } parentInst } parent)
                {
                    postCommitEffects.Add(() => this.DeliverSubOrchestrationCompletionAsync(
                        parentInst.InstanceId,
                        parentInst.ExecutionId,
                        parent.TaskScheduledId,
                        nextStatus,
                        state.SerializedOutput,
                        state.FailureDetails));
                }
            }
            else
            {
                bool statusChanged = nextStatus != previousStatus;
                if (statusChanged || metadataSyncRequired)
                {
                    await state.AwaitPendingMetadataAsync().ConfigureAwait(false);
                    Dictionary<string, string> updatedMetadata = state.BuildBlobMetadata();
                    Task metadataTask = this.UpdateMetadataSafeAsync(state, updatedMetadata, leaseId, cancellationToken);
                    state.PendingMetadataTask = metadataTask;

                    // Suspend/Resume await metadata update so immediate queries observe the new status.
                    // Pending -> Running runs concurrently with activity dispatch for minimal latency.
                    if (metadataSyncRequired)
                    {
                        await metadataTask.ConfigureAwait(false);
                    }
                }

                CompleteWaiters(inboxItems);
            }
        }
        catch (BlobLeaseFencedException fencedEx)
        {
            this.logger.LogWarning(
                fencedEx,
                "Orchestration '{InstanceId}' was fenced during commit; aborting local turn without side effects.",
                state.InstanceId);
            await this.FenceInstanceAsync(state).ConfigureAwait(false);
            FailWaiters(inboxItems, fencedEx);
            return;
        }
        catch (Exception ex)
        {
            // Discard extended session because in-memory orchestrator state may have advanced past committed history.
            await state.DisposeExtendedSessionAsync().ConfigureAwait(false);
            FailWaiters(inboxItems, ex);
            throw;
        }
        finally
        {
            this.orchestrationConcurrency.Release();
        }

        // Strict durability: dispatch all side effects ONLY after AppendBlockAsync has succeeded.
        foreach (Func<Task> effect in postCommitEffects)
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
                            "Unhandled error running post-commit effect for instance '{InstanceId}'.",
                            state.InstanceId);
                    }
                },
                CancellationToken.None);
        }
    }

    async Task CommitContinueAsNewLockedAsync(
        WorkerRuntimeContext runtime,
        ActiveInstanceState state,
        CompleteOrchestrationAction continueAsNewAction,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string leaseId = state.LeaseId!;
        string nextExecutionId = Guid.NewGuid().ToString("N");
        string nextVersion = !string.IsNullOrWhiteSpace(continueAsNewAction.NewVersion)
            ? continueAsNewAction.NewVersion
            : state.Version;

        List<HistoryEvent> carryover = [];
        if (continueAsNewAction.CarryoverEvents is { Count: > 0 })
        {
            carryover.AddRange(continueAsNewAction.CarryoverEvents);
        }

        // Preserve any external events that arrived concurrently in the inbox during this turn.
        List<TaskCompletionSource> preservedWaiters = [];
        lock (state.SyncRoot)
        {
            while (state.Inbox.Count > 0)
            {
                PendingInboxItem pending = state.Inbox.Dequeue();
                if (pending.Event is EventRaisedEvent)
                {
                    carryover.Add(pending.Event);
                }

                if (pending.CommitTcs is not null)
                {
                    preservedWaiters.Add(pending.CommitTcs);
                }
            }
        }

        ExecutionStartedEvent newStart = new(
            EventId: -1,
            Timestamp: now,
            Name: state.Name,
            Version: nextVersion,
            Input: continueAsNewAction.Result,
            OrchestrationInstance: new OrchestrationInstance(state.InstanceId, nextExecutionId),
            ParentInstance: state.ParentInstance,
            Tags: state.Tags.Count > 0 ? state.Tags : null);

        // Step 1: Write crash-safe ContinueAsNew seed to active/{id} BEFORE resetting the append blob.
        ActiveMarkerPayload seedPayload = new(
            ExecutionId: nextExecutionId,
            PendingStart: newStart,
            CarryoverEvents: carryover.Count > 0 ? carryover : null,
            IsContinueAsNewSeed: true);
        await this.store.UploadBlockBlobAsync(
            state.ActiveBlobName,
            NdjsonHistoryLogSerializer.SerializeActiveMarker(seedPayload),
            metadata: null,
            cancellationToken).ConfigureAwait(false);

        // Step 2: Wait for any in-flight metadata update, then reset the append blob to 0 bytes / 0 blocks under lease.
        await state.AwaitPendingMetadataAsync().ConfigureAwait(false);
        Dictionary<string, string> resetMetadata = BlobNaming.CreateBlobMetadata(
            state.InstanceId,
            state.Name,
            nextVersion,
            nextExecutionId,
            OrchestrationRuntimeStatus.Running,
            state.CreatedAt,
            now,
            state.Tags);

        await this.store.CreateAppendBlobAsync(
            state.InstanceBlobName,
            resetMetadata,
            leaseId,
            ifNoneMatch: false,
            cancellationToken).ConfigureAwait(false);

        // Step 3: Reset local execution state and cancel old timers/extended session.
        state.CancelScheduledTimers();
        await state.DisposeExtendedSessionAsync().ConfigureAwait(false);
        state.History.Clear();
        state.AppendOffset = 0;
        state.ExecutionId = nextExecutionId;
        state.Version = nextVersion;
        state.SerializedInput = continueAsNewAction.Result;
        state.SerializedOutput = null;
        state.SerializedCustomStatus = null;
        state.FailureDetails = null;
        state.Status = OrchestrationRuntimeStatus.Running;
        state.LastUpdatedAt = now;

        // Step 4: Execute the new generation's Turn 1 immediately under the held TurnGate (coalesced at offset 0).
        List<PendingInboxItem> nextGenerationItems = new(1 + carryover.Count)
        {
            new PendingInboxItem(newStart),
        };
        foreach (HistoryEvent ev in carryover)
        {
            nextGenerationItems.Add(new PendingInboxItem(ev));
        }

        try
        {
            await this.ExecuteAndCommitTurnLockedAsync(state, nextGenerationItems, cancellationToken).ConfigureAwait(false);
            foreach (TaskCompletionSource waiter in preservedWaiters)
            {
                waiter.TrySetResult();
            }
        }
        catch (Exception ex)
        {
            foreach (TaskCompletionSource waiter in preservedWaiters)
            {
                waiter.TrySetException(ex);
            }

            throw;
        }
    }

    async Task FinalizeTerminalInstanceLockedAsync(
        ActiveInstanceState state,
        string leaseId,
        CancellationToken cancellationToken)
    {
        await state.AwaitPendingMetadataAsync().ConfigureAwait(false);
        Dictionary<string, string> finalMetadata = state.BuildBlobMetadata();
        await this.store.SetMetadataAsync(state.InstanceBlobName, finalMetadata, leaseId, cancellationToken)
            .ConfigureAwait(false);

        await this.store.DeleteBlobIfExistsAsync(state.ActiveBlobName, leaseId: null, cancellationToken)
            .ConfigureAwait(false);

        state.LeaseId = null;
        this.activeInstances.TryRemove(new KeyValuePair<string, ActiveInstanceState>(state.InstanceId, state));
        await state.DisposeSessionAndTimersAsync().ConfigureAwait(false);
        await this.store.ReleaseLeaseAsync(state.InstanceBlobName, leaseId, cancellationToken).ConfigureAwait(false);
    }

    async Task UpdateMetadataSafeAsync(
        ActiveInstanceState state,
        Dictionary<string, string> metadata,
        string leaseId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (state.IsFenced)
            {
                return;
            }

            await this.store.SetMetadataAsync(state.InstanceBlobName, metadata, leaseId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (BlobLeaseFencedException)
        {
            await this.FenceInstanceAsync(state).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(
                ex,
                "Failed to update blob metadata for instance '{InstanceId}'.",
                state.InstanceId);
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

    async Task CreateSubOrchestrationPostCommitAsync(
        CreateSubOrchestrationAction subOrch,
        ParentInstanceInfo parentInfo)
    {
        try
        {
            await this.CreateOrchestrationCoreAsync(
                subOrch.Name,
                subOrch.Version,
                subOrch.InstanceId,
                subOrch.Input,
                subOrch.Tags,
                scheduledStartTime: null,
                dedupeStatuses: [],
                parentInstance: parentInfo,
                parentTraceContext: subOrch.ParentTraceContext,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogError(
                ex,
                "Failed to create sub-orchestration '{SubInstanceId}' for parent '{ParentInstanceId}'.",
                subOrch.InstanceId,
                parentInfo.OrchestrationInstance?.InstanceId);
        }
    }

    async Task DeliverSubOrchestrationCompletionAsync(
        string parentInstanceId,
        string? parentExecutionId,
        int taskScheduledId,
        OrchestrationRuntimeStatus childStatus,
        string? childOutput,
        TaskFailureDetails? childFailure)
    {
        DateTimeOffset now = this.UtcNow();
        HistoryEvent completionEvent = childStatus == OrchestrationRuntimeStatus.Completed
            ? new SubOrchestrationInstanceCompletedEvent(-1, now, taskScheduledId, childOutput)
            : new SubOrchestrationInstanceFailedEvent(
                -1,
                now,
                taskScheduledId,
                childFailure ?? new TaskFailureDetails(
                    "SubOrchestrationFailed",
                    $"Sub-orchestration ended with status '{childStatus}'.",
                    StackTrace: null,
                    InnerFailure: null,
                    Properties: null));

        if (this.activeInstances.TryGetValue(parentInstanceId, out ActiveInstanceState? parentState))
        {
            bool shouldTrigger = false;
            lock (parentState.SyncRoot)
            {
                if (!parentState.IsFenced
                    && !IsTerminal(parentState.Status)
                    && (string.IsNullOrEmpty(parentExecutionId)
                        || string.Equals(parentState.ExecutionId, parentExecutionId, StringComparison.Ordinal))
                    && !HasSubOrchestrationCompletion(parentState, taskScheduledId))
                {
                    parentState.Inbox.Enqueue(new PendingInboxItem(completionEvent));
                    shouldTrigger = true;
                }
            }

            if (shouldTrigger)
            {
                this.TriggerTurnLoop(parentState);
            }

            return;
        }

        // Parent is not yet loaded in memory (for example, during startup recovery ordering).
        // Try recovering the parent first if worker is active, otherwise append an unprocessed input batch.
        if (Volatile.Read(ref this.workerContext) is not null)
        {
            await this.RecoverSingleInstanceAsync(parentInstanceId, CancellationToken.None).ConfigureAwait(false);
            if (this.activeInstances.TryGetValue(parentInstanceId, out ActiveInstanceState? recoveredParent))
            {
                bool shouldTrigger = false;
                lock (recoveredParent.SyncRoot)
                {
                    if (!recoveredParent.IsFenced
                        && !IsTerminal(recoveredParent.Status)
                        && (string.IsNullOrEmpty(parentExecutionId)
                            || string.Equals(recoveredParent.ExecutionId, parentExecutionId, StringComparison.Ordinal))
                        && !HasSubOrchestrationCompletion(recoveredParent, taskScheduledId))
                    {
                        recoveredParent.Inbox.Enqueue(new PendingInboxItem(completionEvent));
                        shouldTrigger = true;
                    }
                }

                if (shouldTrigger)
                {
                    this.TriggerTurnLoop(recoveredParent);
                }

                return;
            }
        }

        await this.AppendColdUnprocessedEventAsync(parentInstanceId, completionEvent, CancellationToken.None)
            .ConfigureAwait(false);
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

    static void FailWaiters(List<PendingInboxItem> items, Exception exception)
    {
        foreach (PendingInboxItem item in items)
        {
            item.CommitTcs?.TrySetException(exception);
        }
    }
}
