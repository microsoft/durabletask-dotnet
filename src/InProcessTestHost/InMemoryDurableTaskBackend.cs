// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.DurableTask.Worker.Execution;

namespace Microsoft.DurableTask.Testing;

/// <summary>
/// A lightweight, Core-free, gRPC-free in-memory Durable Task backend that runs completely in-process.
/// </summary>
public sealed class InMemoryDurableTaskBackend : IAsyncDisposable
{
    readonly ConcurrentDictionary<string, OrchestrationStateEntry> orchestrations = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<EntityInstanceId, EntityStateEntry> entities = new();
    readonly Channel<InMemoryWorkItem> workItems = Channel.CreateUnbounded<InMemoryWorkItem>();
    readonly CancellationTokenSource disposeCts = new();
    readonly ConcurrentDictionary<string, InMemoryWorkItem> inFlightTokens = new(StringComparer.Ordinal);
    int disposed;

    /// <summary>
    /// Creates a new orchestration instance in memory.
    /// </summary>
    /// <param name="name">The orchestrator name.</param>
    /// <param name="version">The optional orchestrator version.</param>
    /// <param name="instanceId">The unique instance ID.</param>
    /// <param name="serializedInput">The optional serialized input.</param>
    /// <param name="tags">Optional tags.</param>
    /// <param name="scheduledStartTime">Optional scheduled start time.</param>
    /// <param name="dedupeStatuses">Optional statuses that prevent overwriting an existing instance.</param>
    /// <param name="parentInstance">Optional parent orchestration metadata.</param>
    /// <returns>The created orchestration instance ID.</returns>
    public string CreateOrchestration(
        string name,
        string? version,
        string instanceId,
        string? serializedInput,
        IReadOnlyDictionary<string, string>? tags = null,
        DateTimeOffset? scheduledStartTime = null,
        IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses = null,
        ParentInstanceInfo? parentInstance = null,
        TraceContext? parentTraceContext = null)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string executionId = Guid.NewGuid().ToString("N");

        OrchestrationStateEntry entry = this.orchestrations.GetOrAdd(instanceId, static id => new OrchestrationStateEntry(id));
        lock (entry.SyncRoot)
        {
            if (entry.Exists)
            {
                if (dedupeStatuses is not null && dedupeStatuses.Contains(entry.Status))
                {
                    throw new OrchestrationAlreadyExistsException(
                        $"An orchestration instance with ID '{instanceId}' already exists with status '{entry.Status}'.");
                }

                if (dedupeStatuses is null && !IsTerminal(entry.Status))
                {
                    throw new OrchestrationAlreadyExistsException(
                        $"An orchestration instance with ID '{instanceId}' already exists with status '{entry.Status}'.");
                }
            }

            entry.ResetForNewExecution(
                name,
                version ?? string.Empty,
                executionId,
                serializedInput,
                tags,
                parentInstance,
                now);

            ExecutionStartedEvent startedEvent = new(
                EventId: -1,
                Timestamp: now,
                Name: name,
                Version: version ?? string.Empty,
                Input: serializedInput,
                OrchestrationInstance: new OrchestrationInstance(instanceId, executionId),
                ParentInstance: parentInstance,
                ScheduledStartTimestamp: scheduledStartTime,
                ParentTraceContext: parentTraceContext,
                Tags: tags);

            if (scheduledStartTime is { } startAt && startAt > now)
            {
                this.ScheduleDelayedEvent(entry, executionId, startAt, startedEvent);
            }
            else
            {
                entry.Inbox.Enqueue(startedEvent);
                this.TryEnqueueOrchestrationWorkItemLocked(entry);
            }
        }

        return instanceId;
    }

    /// <summary>
    /// Raises an external event to an orchestration instance.
    /// </summary>
    /// <param name="instanceId">The target orchestration instance ID.</param>
    /// <param name="eventName">The event name.</param>
    /// <param name="serializedInput">The optional serialized event payload.</param>
    public void RaiseEvent(string instanceId, string eventName, string? serializedInput)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            return;
        }

        lock (entry.SyncRoot)
        {
            if (!entry.Exists || IsTerminal(entry.Status))
            {
                return;
            }

            entry.Inbox.Enqueue(new EventRaisedEvent(-1, DateTimeOffset.UtcNow, eventName, serializedInput));
            this.TryEnqueueOrchestrationWorkItemLocked(entry);
        }
    }

    /// <summary>
    /// Terminates an orchestration instance.
    /// </summary>
    /// <param name="instanceId">The target instance ID.</param>
    /// <param name="serializedOutput">Optional serialized output/reason.</param>
    /// <param name="recursive">Whether to also terminate child sub-orchestrations.</param>
    public void TerminateInstance(string instanceId, string? serializedOutput = null, bool recursive = false)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            return;
        }

        List<string>? childrenToTerminate = null;
        lock (entry.SyncRoot)
        {
            if (!entry.Exists || IsTerminal(entry.Status))
            {
                return;
            }

            if (recursive && entry.ChildInstanceIds.Count > 0)
            {
                childrenToTerminate = [.. entry.ChildInstanceIds];
            }

            entry.Inbox.Enqueue(new ExecutionTerminatedEvent(-1, DateTimeOffset.UtcNow, serializedOutput, recursive));
            this.TryEnqueueOrchestrationWorkItemLocked(entry);
        }

        if (childrenToTerminate is not null)
        {
            foreach (string childId in childrenToTerminate)
            {
                this.TerminateInstance(childId, serializedOutput, recursive: true);
            }
        }
    }

    /// <summary>
    /// Suspends an orchestration instance.
    /// </summary>
    /// <param name="instanceId">The target instance ID.</param>
    /// <param name="reason">Optional suspension reason.</param>
    public void SuspendInstance(string instanceId, string? reason = null)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            return;
        }

        lock (entry.SyncRoot)
        {
            if (!entry.Exists || IsTerminal(entry.Status))
            {
                return;
            }

            entry.Status = OrchestrationRuntimeStatus.Suspended;
            entry.LastUpdatedAt = DateTimeOffset.UtcNow;
            entry.Inbox.Enqueue(new ExecutionSuspendedEvent(-1, entry.LastUpdatedAt, reason));
            this.TryEnqueueOrchestrationWorkItemLocked(entry);
        }
    }

    /// <summary>
    /// Resumes a suspended orchestration instance.
    /// </summary>
    /// <param name="instanceId">The target instance ID.</param>
    /// <param name="reason">Optional resume reason.</param>
    public void ResumeInstance(string instanceId, string? reason = null)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            return;
        }

        lock (entry.SyncRoot)
        {
            if (!entry.Exists || IsTerminal(entry.Status))
            {
                return;
            }

            entry.Status = OrchestrationRuntimeStatus.Running;
            entry.LastUpdatedAt = DateTimeOffset.UtcNow;
            entry.Inbox.Enqueue(new ExecutionResumedEvent(-1, entry.LastUpdatedAt, reason));
            this.TryEnqueueOrchestrationWorkItemLocked(entry);
        }
    }

    /// <summary>
    /// Restarts an existing orchestration instance with its original input.
    /// </summary>
    /// <param name="instanceId">The existing instance ID.</param>
    /// <param name="restartWithNewInstanceId">Whether to generate a new instance ID.</param>
    /// <returns>The restarted instance ID.</returns>
    public string RestartInstance(string instanceId, bool restartWithNewInstanceId = false)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
        }

        string name;
        string version;
        string? input;
        IReadOnlyDictionary<string, string>? tags;

        lock (entry.SyncRoot)
        {
            if (!entry.Exists)
            {
                throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
            }

            if (!restartWithNewInstanceId && !IsTerminal(entry.Status))
            {
                throw new InvalidOperationException($"An orchestration with the instanceId {instanceId} cannot be restarted.");
            }

            name = entry.Name;
            version = entry.Version;
            input = entry.SerializedInput;
            tags = entry.Tags;
        }

        string targetId = restartWithNewInstanceId ? Guid.NewGuid().ToString("N") : instanceId;
        return this.CreateOrchestration(
            name,
            version,
            targetId,
            input,
            tags,
            scheduledStartTime: null,
            dedupeStatuses: []);
    }

    /// <summary>
    /// Gets metadata for a single orchestration instance.
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="includeInputsAndOutputs">Whether to include inputs, outputs, and custom status.</param>
    /// <param name="dataConverter">The data converter to attach to the metadata.</param>
    /// <returns>The orchestration metadata, or <c>null</c> if not found.</returns>
    public OrchestrationMetadata? GetInstance(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            return null;
        }

        lock (entry.SyncRoot)
        {
            return entry.Exists ? entry.ToMetadata(includeInputsAndOutputs, dataConverter) : null;
        }
    }

    /// <summary>
    /// Queries orchestration instances matching the supplied filter.
    /// </summary>
    /// <param name="filter">Optional query filter.</param>
    /// <param name="dataConverter">The data converter to attach to metadata.</param>
    /// <returns>Matching orchestration metadata records.</returns>
    public IReadOnlyList<OrchestrationMetadata> QueryInstances(
        OrchestrationQuery? filter,
        DataConverter dataConverter)
    {
        bool includeIo = filter?.FetchInputsAndOutputs ?? false;
        HashSet<OrchestrationRuntimeStatus>? statuses = filter?.Statuses is not null
            ? [.. filter.Statuses]
            : null;
        List<OrchestrationMetadata> results = [];

        foreach (OrchestrationStateEntry entry in this.orchestrations.Values)
        {
            lock (entry.SyncRoot)
            {
                if (!entry.Exists)
                {
                    continue;
                }

                if (filter?.CreatedFrom is { } from && entry.CreatedAt < from)
                {
                    continue;
                }

                if (filter?.CreatedTo is { } to && entry.CreatedAt > to)
                {
                    continue;
                }

                if (statuses is not null && !statuses.Contains(entry.Status))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filter?.InstanceIdPrefix)
                    && !entry.InstanceId.StartsWith(filter.InstanceIdPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                results.Add(entry.ToMetadata(includeIo, dataConverter));
            }
        }

        return results;
    }

    /// <summary>
    /// Waits for an orchestration instance to leave the <see cref="OrchestrationRuntimeStatus.Pending"/> state.
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="includeInputsAndOutputs">Whether to include inputs and outputs.</param>
    /// <param name="dataConverter">The data converter.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The orchestration metadata.</returns>
    public async Task<OrchestrationMetadata> WaitForInstanceStartAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        OrchestrationStateEntry entry = this.orchestrations.GetOrAdd(instanceId, static id => new OrchestrationStateEntry(id));
        Task waitTask;
        lock (entry.SyncRoot)
        {
            if (entry.Exists && entry.Status != OrchestrationRuntimeStatus.Pending)
            {
                return entry.ToMetadata(includeInputsAndOutputs, dataConverter);
            }

            waitTask = entry.StartedTcs.Task;
        }

        await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (entry.SyncRoot)
        {
            return entry.ToMetadata(includeInputsAndOutputs, dataConverter);
        }
    }

    /// <summary>
    /// Waits for an orchestration instance to reach a terminal state.
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="includeInputsAndOutputs">Whether to include inputs and outputs.</param>
    /// <param name="dataConverter">The data converter.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The orchestration metadata.</returns>
    public async Task<OrchestrationMetadata> WaitForInstanceCompletionAsync(
        string instanceId,
        bool includeInputsAndOutputs,
        DataConverter dataConverter,
        CancellationToken cancellationToken)
    {
        OrchestrationStateEntry entry = this.orchestrations.GetOrAdd(instanceId, static id => new OrchestrationStateEntry(id));
        Task waitTask;
        lock (entry.SyncRoot)
        {
            if (entry.Exists && IsTerminal(entry.Status))
            {
                return entry.ToMetadata(includeInputsAndOutputs, dataConverter);
            }

            waitTask = entry.CompletedTcs.Task;
        }

        await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (entry.SyncRoot)
        {
            return entry.ToMetadata(includeInputsAndOutputs, dataConverter);
        }
    }

    /// <summary>
    /// Gets the recorded history events for an orchestration instance.
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <returns>The immutable list of recorded history events.</returns>
    public IReadOnlyList<HistoryEvent> GetHistory(string instanceId)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
        }

        lock (entry.SyncRoot)
        {
            if (!entry.Exists)
            {
                throw new ArgumentException($"An orchestration with the instanceId {instanceId} was not found.", nameof(instanceId));
            }

            return [.. entry.History];
        }
    }

    /// <summary>
    /// Purges one terminal orchestration instance.
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="recursive">Whether to also purge child sub-orchestrations.</param>
    /// <returns>The purge result.</returns>
    public PurgeResult PurgeInstance(string instanceId, bool recursive = false)
    {
        if (!this.orchestrations.TryGetValue(instanceId, out OrchestrationStateEntry? entry))
        {
            return new PurgeResult(0, isComplete: true);
        }

        int deleted = 0;
        List<string>? children = null;
        lock (entry.SyncRoot)
        {
            if (!entry.Exists || !IsTerminal(entry.Status))
            {
                return new PurgeResult(0, isComplete: true);
            }

            if (recursive && entry.ChildInstanceIds.Count > 0)
            {
                children = [.. entry.ChildInstanceIds];
            }

            entry.Clear();
            deleted = 1;
        }

        this.orchestrations.TryRemove(instanceId, out _);

        if (children is not null)
        {
            foreach (string childId in children)
            {
                deleted += this.PurgeInstance(childId, recursive: true).PurgedInstanceCount;
            }
        }

        return new PurgeResult(deleted, isComplete: true);
    }

    /// <summary>
    /// Purges all terminal orchestration instances matching the supplied filter.
    /// </summary>
    /// <param name="filter">The purge filter.</param>
    /// <param name="recursive">Whether to recursively purge child sub-orchestrations.</param>
    /// <returns>The purge result.</returns>
    public PurgeResult PurgeAllInstances(PurgeInstancesFilter filter, bool recursive = false)
    {
        HashSet<OrchestrationRuntimeStatus>? statuses = filter.Statuses is not null
            ? [.. filter.Statuses]
            : null;
        List<string> toPurge = [];

        foreach (OrchestrationStateEntry entry in this.orchestrations.Values)
        {
            lock (entry.SyncRoot)
            {
                if (!entry.Exists || !IsTerminal(entry.Status))
                {
                    continue;
                }

                if (filter.CreatedFrom is { } from && entry.CreatedAt < from)
                {
                    continue;
                }

                if (filter.CreatedTo is { } to && entry.CreatedAt > to)
                {
                    continue;
                }

                if (statuses is not null && !statuses.Contains(entry.Status))
                {
                    continue;
                }

                toPurge.Add(entry.InstanceId);
            }
        }

        int total = 0;
        foreach (string id in toPurge)
        {
            total += this.PurgeInstance(id, recursive).PurgedInstanceCount;
        }

        return new PurgeResult(total, isComplete: true);
    }

    /// <summary>
    /// Signals a durable entity from a client or external caller.
    /// </summary>
    /// <param name="entityId">The target entity ID.</param>
    /// <param name="operationName">The operation name.</param>
    /// <param name="serializedInput">Optional serialized input.</param>
    /// <param name="scheduledTime">Optional scheduled delivery time.</param>
    public void SignalEntity(
        EntityInstanceId entityId,
        string operationName,
        string? serializedInput,
        DateTimeOffset? scheduledTime = null)
    {
        string requestId = Guid.NewGuid().ToString("N");
        EntityInboxMessage message = new(
            Kind: EntityMessageKind.Signal,
            RequestId: requestId,
            Operation: operationName,
            Input: serializedInput,
            ParentInstanceId: null,
            ParentExecutionId: null,
            LockSet: null,
            LockPosition: 0,
            CriticalSectionId: null);

        if (scheduledTime is { } due && due > DateTimeOffset.UtcNow)
        {
            this.ScheduleDelayedEntityMessage(entityId, due, message);
        }
        else
        {
            this.EnqueueEntityMessage(entityId, message);
        }
    }

    /// <summary>
    /// Gets metadata for a single entity instance.
    /// </summary>
    /// <param name="entityId">The entity ID.</param>
    /// <param name="includeState">Whether to include serialized state.</param>
    /// <param name="dataConverter">The data converter.</param>
    /// <returns>The entity metadata, or <c>null</c> if it does not exist.</returns>
    public EntityMetadata? GetEntity(EntityInstanceId entityId, bool includeState, DataConverter dataConverter)
    {
        if (!this.entities.TryGetValue(entityId, out EntityStateEntry? entry))
        {
            return null;
        }

        lock (entry.SyncRoot)
        {
            if (entry.State is null && entry.LockedBy is null)
            {
                return null;
            }

            SerializedData? data = includeState && entry.State is not null
                ? new SerializedData(entry.State, dataConverter)
                : null;
            return new EntityMetadata(entityId, data)
            {
                LastModifiedTime = entry.LastModifiedTime,
                BacklogQueueSize = entry.Inbox.Count,
                LockedBy = entry.LockedBy,
            };
        }
    }

    /// <summary>
    /// Queries entities matching the supplied filter.
    /// </summary>
    /// <param name="filter">Optional query filter.</param>
    /// <param name="dataConverter">The data converter.</param>
    /// <returns>Matching entity metadata records.</returns>
    public IReadOnlyList<EntityMetadata> QueryEntities(EntityQuery? filter, DataConverter dataConverter)
    {
        bool includeState = filter?.IncludeState ?? true;
        bool includeTransient = filter?.IncludeTransient ?? false;
        string startsWith = filter?.InstanceIdStartsWith ?? string.Empty;
        List<EntityMetadata> results = [];

        foreach (EntityStateEntry entry in this.entities.Values)
        {
            lock (entry.SyncRoot)
            {
                if (!includeTransient && entry.State is null)
                {
                    continue;
                }

                string idString = entry.EntityId.ToString();
                if (!string.IsNullOrEmpty(startsWith)
                    && !idString.StartsWith(startsWith, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (filter?.LastModifiedFrom is { } from && entry.LastModifiedTime < from)
                {
                    continue;
                }

                if (filter?.LastModifiedTo is { } to && entry.LastModifiedTime > to)
                {
                    continue;
                }

                SerializedData? data = includeState && entry.State is not null
                    ? new SerializedData(entry.State, dataConverter)
                    : null;
                results.Add(new EntityMetadata(entry.EntityId, data)
                {
                    LastModifiedTime = entry.LastModifiedTime,
                    BacklogQueueSize = entry.Inbox.Count,
                    LockedBy = entry.LockedBy,
                });
            }
        }

        return results;
    }

    /// <summary>
    /// Cleans empty entities and orphaned locks from in-memory storage.
    /// </summary>
    /// <param name="request">The clean storage request.</param>
    /// <returns>The clean storage result.</returns>
    public CleanEntityStorageResult CleanEntityStorage(CleanEntityStorageRequest request)
    {
        int removed = 0;
        int released = 0;

        foreach ((EntityInstanceId id, EntityStateEntry entry) in this.entities.ToArray())
        {
            bool remove = false;
            lock (entry.SyncRoot)
            {
                if (request.ReleaseOrphanedLocks && entry.LockedBy is not null)
                {
                    bool holderActive = entry.LockOwnerInstanceId is not null
                        && this.orchestrations.TryGetValue(entry.LockOwnerInstanceId, out OrchestrationStateEntry? owner)
                        && !IsTerminal(owner.Status);
                    if (!holderActive)
                    {
                        entry.LockedBy = null;
                        entry.LockOwnerInstanceId = null;
                        released++;
                        this.TryEnqueueEntityWorkItemLocked(entry);
                    }
                }

                if (request.RemoveEmptyEntities && entry.State is null && entry.LockedBy is null && entry.Inbox.Count == 0 && !entry.IsProcessing)
                {
                    remove = true;
                }
            }

            if (remove && this.entities.TryRemove(id, out _))
            {
                removed++;
            }
        }

        return new CleanEntityStorageResult
        {
            EmptyEntitiesRemoved = removed,
            OrphanedLocksReleased = released,
        };
    }

    /// <summary>
    /// Reads work items as they become ready for worker processing.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>An async stream of native work items.</returns>
    public IAsyncEnumerable<InMemoryWorkItem> ReadWorkItemsAsync(CancellationToken cancellationToken)
    {
        return this.workItems.Reader.ReadAllAsync(cancellationToken);
    }

    /// <summary>
    /// Commits the result of an orchestration turn.
    /// </summary>
    /// <param name="completionToken">The work-item completion token.</param>
    /// <param name="result">The execution result produced by the worker.</param>
    public void CompleteOrchestrationWorkItem(
        string completionToken,
        OrchestrationExecutionResult result,
        string? orchestrationSpanId = null,
        DateTimeOffset? orchestrationSpanStartTime = null)
    {
        if (!this.inFlightTokens.TryRemove(completionToken, out InMemoryWorkItem? workItem)
            || workItem.OrchestrationRequest is not { } request)
        {
            return;
        }

        if (!this.orchestrations.TryGetValue(request.InstanceId, out OrchestrationStateEntry? entry))
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<Action> postCommitEffects = [];

        lock (entry.SyncRoot)
        {
            entry.IsProcessing = false;

            if (!entry.Exists || !string.Equals(entry.ExecutionId, request.ExecutionId, StringComparison.Ordinal))
            {
                return;
            }

            if (!string.IsNullOrEmpty(orchestrationSpanId))
            {
                entry.OrchestrationSpanId = orchestrationSpanId;
                entry.OrchestrationSpanStartTime = orchestrationSpanStartTime;
            }

            // Commit new events from this turn.
            entry.History.AddRange(request.NewEvents);
            entry.SerializedCustomStatus = result.CustomStatus;
            entry.LastUpdatedAt = now;

            if (entry.Status == OrchestrationRuntimeStatus.Pending)
            {
                entry.Status = OrchestrationRuntimeStatus.Running;
                entry.StartedTcs.TrySetResult();
            }

            bool continuedAsNew = false;
            CompleteOrchestrationAction? continueAsNewAction = null;

            foreach (OrchestratorAction action in result.Actions)
            {
                switch (action)
                {
                    case ScheduleTaskAction scheduleTask:
                        entry.History.Add(new TaskScheduledEvent(
                            scheduleTask.Id,
                            now,
                            scheduleTask.Name,
                            scheduleTask.Version,
                            scheduleTask.Input,
                            ParentTraceContext: scheduleTask.ParentTraceContext,
                            Tags: scheduleTask.Tags));

                        ActivityExecutionRequest activityReq = new(
                            new OrchestrationInstance(entry.InstanceId, entry.ExecutionId),
                            scheduleTask.Name,
                            scheduleTask.Version,
                            scheduleTask.Id,
                            scheduleTask.Input,
                            scheduleTask.Tags,
                            scheduleTask.ParentTraceContext);
                        postCommitEffects.Add(() => this.EnqueueActivityWorkItem(activityReq));
                        break;

                    case CreateSubOrchestrationAction subOrch:
                        entry.History.Add(new SubOrchestrationInstanceCreatedEvent(
                            subOrch.Id,
                            now,
                            subOrch.InstanceId,
                            subOrch.Name,
                            subOrch.Version,
                            subOrch.Input,
                            ParentTraceContext: subOrch.ParentTraceContext,
                            Tags: subOrch.Tags));
                        entry.ChildInstanceIds.Add(subOrch.InstanceId);

                        ParentInstanceInfo parentInfo = new(
                            subOrch.Id,
                            entry.Name,
                            entry.Version,
                            new OrchestrationInstance(entry.InstanceId, entry.ExecutionId));
                        postCommitEffects.Add(() => this.CreateOrchestration(
                            subOrch.Name,
                            subOrch.Version,
                            subOrch.InstanceId,
                            subOrch.Input,
                            subOrch.Tags,
                            scheduledStartTime: null,
                            dedupeStatuses: [],
                            parentInstance: parentInfo,
                            parentTraceContext: subOrch.ParentTraceContext));
                        break;

                    case CreateTimerAction createTimer:
                        entry.History.Add(new TimerCreatedEvent(createTimer.Id, now, createTimer.FireAt));
                        string timerExecId = entry.ExecutionId;
                        postCommitEffects.Add(() => this.ScheduleTimer(entry, timerExecId, createTimer.Id, createTimer.FireAt));
                        break;

                    case SendEventAction sendEvent:
                        entry.History.Add(new EventSentEvent(
                            sendEvent.Id,
                            now,
                            sendEvent.Instance.InstanceId,
                            sendEvent.EventName,
                            sendEvent.EventData));
                        postCommitEffects.Add(() => this.RaiseEvent(
                            sendEvent.Instance.InstanceId,
                            sendEvent.EventName,
                            sendEvent.EventData));
                        break;

                    case SendEntityOperationSignalAction signalEntity:
                        entry.History.Add(new EntityOperationSignaledEvent(
                            signalEntity.Id,
                            now,
                            signalEntity.RequestId,
                            signalEntity.Operation,
                            signalEntity.ScheduledTime,
                            signalEntity.Input,
                            signalEntity.TargetEntity.ToString()));
                        postCommitEffects.Add(() =>
                        {
                            EntityInboxMessage msg = new(
                                EntityMessageKind.Signal,
                                signalEntity.RequestId,
                                signalEntity.Operation,
                                signalEntity.Input,
                                ParentInstanceId: null,
                                ParentExecutionId: null,
                                LockSet: null,
                                LockPosition: 0,
                                CriticalSectionId: null);
                            if (signalEntity.ScheduledTime is { } due && due > DateTimeOffset.UtcNow)
                            {
                                this.ScheduleDelayedEntityMessage(signalEntity.TargetEntity, due, msg);
                            }
                            else
                            {
                                this.EnqueueEntityMessage(signalEntity.TargetEntity, msg);
                            }
                        });
                        break;

                    case SendEntityOperationCallAction callEntity:
                        entry.History.Add(new EntityOperationCalledEvent(
                            callEntity.Id,
                            now,
                            callEntity.RequestId,
                            callEntity.Operation,
                            callEntity.ScheduledTime,
                            callEntity.Input,
                            callEntity.ParentInstanceId,
                            callEntity.ParentExecutionId,
                            callEntity.TargetEntity.ToString()));
                        postCommitEffects.Add(() => this.EnqueueEntityMessage(
                            callEntity.TargetEntity,
                            new EntityInboxMessage(
                                EntityMessageKind.Call,
                                callEntity.RequestId,
                                callEntity.Operation,
                                callEntity.Input,
                                callEntity.ParentInstanceId,
                                callEntity.ParentExecutionId,
                                LockSet: null,
                                LockPosition: 0,
                                CriticalSectionId: null)));
                        break;

                    case SendEntityLockRequestAction lockRequest:
                        string[] lockSetStrings = lockRequest.LockSet.Select(e => e.ToString()).ToArray();
                        entry.History.Add(new EntityLockRequestedEvent(
                            lockRequest.Id,
                            now,
                            lockRequest.CriticalSectionId,
                            lockSetStrings,
                            lockRequest.Position,
                            lockRequest.ParentInstanceId));
                        postCommitEffects.Add(() => this.EnqueueEntityMessage(
                            lockRequest.LockSet[lockRequest.Position],
                            new EntityInboxMessage(
                                EntityMessageKind.LockRequest,
                                lockRequest.CriticalSectionId,
                                Operation: null,
                                Input: null,
                                lockRequest.ParentInstanceId,
                                entry.ExecutionId,
                                lockRequest.LockSet,
                                lockRequest.Position,
                                lockRequest.CriticalSectionId)));
                        break;

                    case SendEntityUnlockAction unlockAction:
                        entry.History.Add(new EntityUnlockSentEvent(
                            unlockAction.Id,
                            now,
                            unlockAction.CriticalSectionId,
                            unlockAction.ParentInstanceId,
                            unlockAction.TargetEntity.ToString()));
                        postCommitEffects.Add(() => this.ReleaseEntityLock(
                            unlockAction.TargetEntity,
                            unlockAction.CriticalSectionId));
                        break;

                    case TerminateOrchestrationAction terminateAction:
                        postCommitEffects.Add(() => this.TerminateInstance(
                            terminateAction.InstanceId,
                            terminateAction.Reason,
                            terminateAction.Recurse));
                        break;

                    case CompleteOrchestrationAction complete:
#pragma warning disable CS0618 // ContinuedAsNew status
                        if (complete.OrchestrationStatus == OrchestrationRuntimeStatus.ContinuedAsNew)
#pragma warning restore CS0618
                        {
                            continuedAsNew = true;
                            continueAsNewAction = complete;
                            entry.History.Add(new ContinueAsNewEvent(complete.Id, now, complete.Result));
                        }
                        else
                        {
                            entry.History.Add(new ExecutionCompletedEvent(
                                complete.Id,
                                now,
                                complete.OrchestrationStatus,
                                complete.Result,
                                complete.FailureDetails));

                            entry.Status = complete.OrchestrationStatus;
                            entry.SerializedOutput = complete.Result;
                            entry.FailureDetails = complete.FailureDetails;
                            entry.LastUpdatedAt = now;
                            entry.StartedTcs.TrySetResult();
                            entry.CompletedTcs.TrySetResult();

                            if (entry.ParentInstance is { OrchestrationInstance: { } parentInst } parent)
                            {
                                string parentId = parentInst.InstanceId;
                                string? parentExecId = parentInst.ExecutionId;
                                int parentTaskId = parent.TaskScheduledId;
                                OrchestrationRuntimeStatus terminalStatus = complete.OrchestrationStatus;
                                string? terminalResult = complete.Result;
                                TaskFailureDetails? terminalFailure = complete.FailureDetails;
                                postCommitEffects.Add(() => this.DeliverSubOrchestrationCompletion(
                                    parentId,
                                    parentExecId,
                                    parentTaskId,
                                    terminalStatus,
                                    terminalResult,
                                    terminalFailure));
                            }
                        }

                        break;
                }
            }

            entry.History.Add(new OrchestratorCompletedEvent(-1, now));

            if (continuedAsNew && continueAsNewAction is not null)
            {
                string nextExecutionId = Guid.NewGuid().ToString("N");
                string nextVersion = !string.IsNullOrWhiteSpace(continueAsNewAction.NewVersion)
                    ? continueAsNewAction.NewVersion
                    : entry.Version;
                string nextName = entry.Name;
                IReadOnlyDictionary<string, string>? nextTags = entry.Tags;
                ParentInstanceInfo? parent = entry.ParentInstance;

                List<HistoryEvent> remainingInbox = [];
                while (entry.Inbox.Count > 0)
                {
                    remainingInbox.Add(entry.Inbox.Dequeue());
                }

                entry.ResetForContinueAsNew(nextVersion, nextExecutionId, continueAsNewAction.Result, now);
                entry.Inbox.Enqueue(new ExecutionStartedEvent(
                    EventId: -1,
                    Timestamp: now,
                    Name: nextName,
                    Version: nextVersion,
                    Input: continueAsNewAction.Result,
                    OrchestrationInstance: new OrchestrationInstance(entry.InstanceId, nextExecutionId),
                    ParentInstance: parent,
                    Tags: nextTags));

                if (continueAsNewAction.CarryoverEvents is not null)
                {
                    foreach (HistoryEvent carryover in continueAsNewAction.CarryoverEvents)
                    {
                        entry.Inbox.Enqueue(carryover);
                    }
                }

                foreach (HistoryEvent pending in remainingInbox)
                {
                    if (pending is EventRaisedEvent)
                    {
                        entry.Inbox.Enqueue(pending);
                    }
                }

                this.TryEnqueueOrchestrationWorkItemLocked(entry);
            }
            else if (!IsTerminal(entry.Status) && entry.Inbox.Count > 0)
            {
                this.TryEnqueueOrchestrationWorkItemLocked(entry);
            }
        }

        foreach (Action effect in postCommitEffects)
        {
            effect();
        }
    }

    /// <summary>
    /// Completes an activity work item and delivers its result back to the calling orchestration.
    /// </summary>
    /// <param name="completionToken">The work-item completion token.</param>
    /// <param name="result">The activity execution result.</param>
    public void CompleteActivityWorkItem(string completionToken, ActivityExecutionResult result)
    {
        if (!this.inFlightTokens.TryRemove(completionToken, out InMemoryWorkItem? workItem)
            || workItem.ActivityRequest is not { } request)
        {
            return;
        }

        if (!this.orchestrations.TryGetValue(request.OrchestrationInstance.InstanceId, out OrchestrationStateEntry? entry))
        {
            return;
        }

        lock (entry.SyncRoot)
        {
            if (!entry.Exists
                || IsTerminal(entry.Status)
                || !string.Equals(entry.ExecutionId, request.OrchestrationInstance.ExecutionId, StringComparison.Ordinal))
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            HistoryEvent responseEvent = result.FailureDetails is not null
                ? new TaskFailedEvent(-1, now, request.TaskId, result.FailureDetails)
                : new TaskCompletedEvent(-1, now, request.TaskId, result.Result);

            entry.Inbox.Enqueue(responseEvent);
            this.TryEnqueueOrchestrationWorkItemLocked(entry);
        }
    }

    /// <summary>
    /// Completes an entity batch work item, updating entity state and delivering call replies and outgoing actions.
    /// </summary>
    /// <param name="completionToken">The work-item completion token.</param>
    /// <param name="result">The entity batch execution result.</param>
    public void CompleteEntityWorkItem(string completionToken, EntityBatchResult result)
    {
        if (!this.inFlightTokens.TryRemove(completionToken, out InMemoryWorkItem? workItem)
            || workItem.EntityBatchRequest is not { } request
            || workItem.EntityBatchMessages is not { } messages)
        {
            return;
        }

        if (!this.entities.TryGetValue(request.InstanceId, out EntityStateEntry? entry))
        {
            return;
        }

        List<Action> postCommitEffects = [];
        lock (entry.SyncRoot)
        {
            entry.IsProcessing = false;

            if (result.FailureDetails is null)
            {
                entry.State = result.EntityState;
                entry.LastModifiedTime = DateTimeOffset.UtcNow;

                for (int i = 0; i < Math.Min(result.Results.Count, messages.Count); i++)
                {
                    EntityInboxMessage msg = messages[i];
                    EntityOperationResult opResult = result.Results[i];
                    if (msg.Kind == EntityMessageKind.Call && msg.ParentInstanceId is not null)
                    {
                        string parentId = msg.ParentInstanceId;
                        string? parentExecId = msg.ParentExecutionId;
                        string reqId = msg.RequestId;
                        postCommitEffects.Add(() => this.DeliverEntityCallResponse(parentId, parentExecId, reqId, opResult));
                    }
                }

                foreach (EntityOperationAction action in result.Actions)
                {
                    switch (action)
                    {
                        case SendSignalEntityAction signal:
                            EntityInstanceId targetId = EntityInstanceId.FromString(signal.InstanceId);
                            postCommitEffects.Add(() => this.SignalEntity(targetId, signal.Name, signal.Input, signal.ScheduledTime));
                            break;
                        case StartNewOrchestrationEntityAction startOrch:
                            postCommitEffects.Add(() => this.CreateOrchestration(
                                startOrch.Name,
                                startOrch.Version,
                                startOrch.InstanceId,
                                startOrch.Input,
                                startOrch.Tags,
                                startOrch.ScheduledStartTime));
                            break;
                    }
                }
            }

            this.TryEnqueueEntityWorkItemLocked(entry);
        }

        foreach (Action effect in postCommitEffects)
        {
            effect();
        }
    }

    /// <summary>
    /// Abandons an in-flight work item so it can be retried or cleaned up.
    /// </summary>
    /// <param name="completionToken">The work-item completion token.</param>
    public void AbandonWorkItem(string completionToken)
    {
        if (!this.inFlightTokens.TryRemove(completionToken, out InMemoryWorkItem? workItem))
        {
            return;
        }

        if (workItem.OrchestrationRequest is { } orchReq
            && this.orchestrations.TryGetValue(orchReq.InstanceId, out OrchestrationStateEntry? entry))
        {
            lock (entry.SyncRoot)
            {
                entry.IsProcessing = false;
                foreach (HistoryEvent ev in orchReq.NewEvents)
                {
                    if (ev is not OrchestratorStartedEvent)
                    {
                        entry.Inbox.Enqueue(ev);
                    }
                }

                this.TryEnqueueOrchestrationWorkItemLocked(entry);
            }
        }
        else if (workItem.EntityBatchRequest is { } entityReq
            && this.entities.TryGetValue(entityReq.InstanceId, out EntityStateEntry? entityEntry))
        {
            lock (entityEntry.SyncRoot)
            {
                entityEntry.IsProcessing = false;
                this.TryEnqueueEntityWorkItemLocked(entityEntry);
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 0)
        {
            this.disposeCts.Cancel();
            this.workItems.Writer.TryComplete();
            this.disposeCts.Dispose();
        }

        return default;
    }

    static bool IsTerminal(OrchestrationRuntimeStatus status)
        => status is OrchestrationRuntimeStatus.Completed
            or OrchestrationRuntimeStatus.Failed
            or OrchestrationRuntimeStatus.Terminated;

    void TryEnqueueOrchestrationWorkItemLocked(OrchestrationStateEntry entry)
    {
        if (entry.IsProcessing || !entry.Exists || IsTerminal(entry.Status) || entry.Inbox.Count == 0)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        List<HistoryEvent> newEvents = [new OrchestratorStartedEvent(-1, now)];
        while (entry.Inbox.Count > 0)
        {
            newEvents.Add(entry.Inbox.Dequeue());
        }

        OrchestrationExecutionRequest request = new(
            entry.InstanceId,
            entry.ExecutionId,
            PastEvents: [.. entry.History],
            NewEvents: newEvents);

        entry.IsProcessing = true;
        string token = Guid.NewGuid().ToString("N");
        InMemoryWorkItem workItem = InMemoryWorkItem.ForOrchestration(
            token,
            request,
            entry.OrchestrationSpanId,
            entry.OrchestrationSpanStartTime);
        this.inFlightTokens[token] = workItem;
        this.workItems.Writer.TryWrite(workItem);
    }

    void EnqueueActivityWorkItem(ActivityExecutionRequest request)
    {
        string token = Guid.NewGuid().ToString("N");
        InMemoryWorkItem workItem = InMemoryWorkItem.ForActivity(token, request);
        this.inFlightTokens[token] = workItem;
        this.workItems.Writer.TryWrite(workItem);
    }

    void EnqueueEntityMessage(EntityInstanceId entityId, EntityInboxMessage message)
    {
        EntityStateEntry entry = this.entities.GetOrAdd(entityId, static id => new EntityStateEntry(id));
        lock (entry.SyncRoot)
        {
            entry.Inbox.Add(message);
            this.TryEnqueueEntityWorkItemLocked(entry);
        }
    }

    void ReleaseEntityLock(EntityInstanceId entityId, string criticalSectionId)
    {
        if (!this.entities.TryGetValue(entityId, out EntityStateEntry? entry))
        {
            return;
        }

        lock (entry.SyncRoot)
        {
            if (string.Equals(entry.LockedBy, criticalSectionId, StringComparison.Ordinal))
            {
                entry.LockedBy = null;
                entry.LockOwnerInstanceId = null;
                this.TryEnqueueEntityWorkItemLocked(entry);
            }
        }
    }

    void TryEnqueueEntityWorkItemLocked(EntityStateEntry entry)
    {
        if (entry.IsProcessing || entry.Inbox.Count == 0)
        {
            return;
        }

        // First process any eligible lock acquisition if currently unlocked.
        while (entry.LockedBy is null && entry.Inbox.Count > 0 && entry.Inbox[0].Kind == EntityMessageKind.LockRequest)
        {
            EntityInboxMessage lockMsg = entry.Inbox[0];
            entry.Inbox.RemoveAt(0);
            entry.LockedBy = lockMsg.CriticalSectionId;
            entry.LockOwnerInstanceId = lockMsg.ParentInstanceId;
            entry.LastModifiedTime = DateTimeOffset.UtcNow;

            IReadOnlyList<EntityInstanceId> lockSet = lockMsg.LockSet!;
            int nextPosition = lockMsg.LockPosition + 1;
            if (nextPosition < lockSet.Count)
            {
                EntityInstanceId nextEntity = lockSet[nextPosition];
                EntityInboxMessage forwarded = lockMsg with { LockPosition = nextPosition };
                _ = Task.Run(() => this.EnqueueEntityMessage(nextEntity, forwarded));
            }
            else if (lockMsg.ParentInstanceId is not null && lockMsg.CriticalSectionId is not null)
            {
                string parentId = lockMsg.ParentInstanceId;
                string? parentExecId = lockMsg.ParentExecutionId;
                string csId = lockMsg.CriticalSectionId;
                _ = Task.Run(() => this.DeliverEntityLockGranted(parentId, parentExecId, csId));
            }
        }

        // Gather eligible operation messages (when locked, only messages from the lock owner).
        List<EntityInboxMessage> eligible = [];
        for (int i = 0; i < entry.Inbox.Count; i++)
        {
            EntityInboxMessage msg = entry.Inbox[i];
            if (msg.Kind == EntityMessageKind.LockRequest)
            {
                // Preserve lock request ordering for unlocked entities.
                if (entry.LockedBy is null)
                {
                    break;
                }

                continue;
            }

            if (entry.LockedBy is not null && !string.Equals(msg.ParentInstanceId, entry.LockOwnerInstanceId, StringComparison.Ordinal))
            {
                continue;
            }

            eligible.Add(msg);
            entry.Inbox.RemoveAt(i);
            i--;
        }

        if (eligible.Count == 0)
        {
            return;
        }

        List<EntityOperationRequest> operations = eligible
            .Select(m => new EntityOperationRequest(m.Operation!, m.RequestId, m.Input))
            .ToList();

        EntityBatchRequest batchRequest = new(entry.EntityId, entry.State, operations);
        entry.IsProcessing = true;
        string token = Guid.NewGuid().ToString("N");
        InMemoryWorkItem workItem = InMemoryWorkItem.ForEntity(token, batchRequest, eligible);
        this.inFlightTokens[token] = workItem;
        this.workItems.Writer.TryWrite(workItem);
    }

    void DeliverSubOrchestrationCompletion(
        string parentInstanceId,
        string? parentExecutionId,
        int taskScheduledId,
        OrchestrationRuntimeStatus status,
        string? result,
        TaskFailureDetails? failureDetails)
    {
        if (!this.orchestrations.TryGetValue(parentInstanceId, out OrchestrationStateEntry? parentEntry))
        {
            return;
        }

        lock (parentEntry.SyncRoot)
        {
            if (!parentEntry.Exists
                || IsTerminal(parentEntry.Status)
                || (parentExecutionId is not null && !string.Equals(parentEntry.ExecutionId, parentExecutionId, StringComparison.Ordinal)))
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            HistoryEvent completionEvent = status == OrchestrationRuntimeStatus.Completed
                ? new SubOrchestrationInstanceCompletedEvent(-1, now, taskScheduledId, result)
                : new SubOrchestrationInstanceFailedEvent(
                    -1,
                    now,
                    taskScheduledId,
                    failureDetails ?? new TaskFailureDetails("SubOrchestrationFailed", $"Sub-orchestration ended with status '{status}'.", null, null, null));

            parentEntry.Inbox.Enqueue(completionEvent);
            this.TryEnqueueOrchestrationWorkItemLocked(parentEntry);
        }
    }

    void DeliverEntityCallResponse(
        string parentInstanceId,
        string? parentExecutionId,
        string requestId,
        EntityOperationResult opResult)
    {
        if (!this.orchestrations.TryGetValue(parentInstanceId, out OrchestrationStateEntry? parentEntry))
        {
            return;
        }

        lock (parentEntry.SyncRoot)
        {
            if (!parentEntry.Exists
                || IsTerminal(parentEntry.Status)
                || (parentExecutionId is not null && !string.Equals(parentEntry.ExecutionId, parentExecutionId, StringComparison.Ordinal)))
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            HistoryEvent responseEvent = opResult.FailureDetails is not null
                ? new EntityOperationFailedEvent(-1, now, requestId, opResult.FailureDetails)
                : new EntityOperationCompletedEvent(-1, now, requestId, opResult.Result);

            parentEntry.Inbox.Enqueue(responseEvent);
            this.TryEnqueueOrchestrationWorkItemLocked(parentEntry);
        }
    }

    void DeliverEntityLockGranted(string parentInstanceId, string? parentExecutionId, string criticalSectionId)
    {
        if (!this.orchestrations.TryGetValue(parentInstanceId, out OrchestrationStateEntry? parentEntry))
        {
            return;
        }

        lock (parentEntry.SyncRoot)
        {
            if (!parentEntry.Exists
                || IsTerminal(parentEntry.Status)
                || (parentExecutionId is not null && !string.Equals(parentEntry.ExecutionId, parentExecutionId, StringComparison.Ordinal)))
            {
                return;
            }

            parentEntry.Inbox.Enqueue(new EntityLockGrantedEvent(-1, DateTimeOffset.UtcNow, criticalSectionId));
            this.TryEnqueueOrchestrationWorkItemLocked(parentEntry);
        }
    }

    void ScheduleTimer(OrchestrationStateEntry entry, string executionId, int timerId, DateTimeOffset fireAt)
    {
        _ = Task.Run(async () =>
        {
            TimeSpan delay = fireAt - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, this.disposeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            lock (entry.SyncRoot)
            {
                if (!entry.Exists
                    || IsTerminal(entry.Status)
                    || !string.Equals(entry.ExecutionId, executionId, StringComparison.Ordinal))
                {
                    return;
                }

                entry.Inbox.Enqueue(new TimerFiredEvent(-1, DateTimeOffset.UtcNow, fireAt, timerId));
                this.TryEnqueueOrchestrationWorkItemLocked(entry);
            }
        });
    }

    void ScheduleDelayedEvent(OrchestrationStateEntry entry, string executionId, DateTimeOffset dueTime, HistoryEvent historyEvent)
    {
        _ = Task.Run(async () =>
        {
            TimeSpan delay = dueTime - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, this.disposeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            lock (entry.SyncRoot)
            {
                if (!entry.Exists
                    || IsTerminal(entry.Status)
                    || !string.Equals(entry.ExecutionId, executionId, StringComparison.Ordinal))
                {
                    return;
                }

                entry.Inbox.Enqueue(historyEvent);
                this.TryEnqueueOrchestrationWorkItemLocked(entry);
            }
        });
    }

    void ScheduleDelayedEntityMessage(EntityInstanceId entityId, DateTimeOffset dueTime, EntityInboxMessage message)
    {
        _ = Task.Run(async () =>
        {
            TimeSpan delay = dueTime - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, this.disposeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            this.EnqueueEntityMessage(entityId, message);
        });
    }

    sealed class OrchestrationStateEntry
    {
        public OrchestrationStateEntry(string instanceId)
        {
            this.InstanceId = instanceId;
        }

        public object SyncRoot { get; } = new();

        public string InstanceId { get; }

        public bool Exists { get; private set; }

        public string Name { get; private set; } = string.Empty;

        public string Version { get; private set; } = string.Empty;

        public string ExecutionId { get; private set; } = string.Empty;

        public OrchestrationRuntimeStatus Status { get; set; } = OrchestrationRuntimeStatus.Pending;

        public DateTimeOffset CreatedAt { get; private set; }

        public DateTimeOffset LastUpdatedAt { get; set; }

        public string? SerializedInput { get; private set; }

        public string? SerializedOutput { get; set; }

        public string? SerializedCustomStatus { get; set; }

        public TaskFailureDetails? FailureDetails { get; set; }

        public IReadOnlyDictionary<string, string>? Tags { get; private set; }

        public ParentInstanceInfo? ParentInstance { get; private set; }

        public string? OrchestrationSpanId { get; set; }

        public DateTimeOffset? OrchestrationSpanStartTime { get; set; }

        public List<HistoryEvent> History { get; } = [];

        public Queue<HistoryEvent> Inbox { get; } = new();

        public HashSet<string> ChildInstanceIds { get; } = new(StringComparer.Ordinal);

        public bool IsProcessing { get; set; }

        public TaskCompletionSource StartedTcs { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CompletedTcs { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResetForNewExecution(
            string name,
            string version,
            string executionId,
            string? serializedInput,
            IReadOnlyDictionary<string, string>? tags,
            ParentInstanceInfo? parentInstance,
            DateTimeOffset now)
        {
            this.Exists = true;
            this.Name = name;
            this.Version = version;
            this.ExecutionId = executionId;
            this.Status = OrchestrationRuntimeStatus.Pending;
            this.CreatedAt = now;
            this.LastUpdatedAt = now;
            this.SerializedInput = serializedInput;
            this.SerializedOutput = null;
            this.SerializedCustomStatus = null;
            this.FailureDetails = null;
            this.Tags = tags is not null ? new Dictionary<string, string>(tags) : null;
            this.ParentInstance = parentInstance;
            this.OrchestrationSpanId = null;
            this.OrchestrationSpanStartTime = null;
            this.History.Clear();
            this.Inbox.Clear();
            this.ChildInstanceIds.Clear();
            this.IsProcessing = false;
            if (this.StartedTcs.Task.IsCompleted)
            {
                this.StartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (this.CompletedTcs.Task.IsCompleted)
            {
                this.CompletedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void ResetForContinueAsNew(string version, string executionId, string? serializedInput, DateTimeOffset now)
        {
            this.Version = version;
            this.ExecutionId = executionId;
            this.Status = OrchestrationRuntimeStatus.Running;
            this.LastUpdatedAt = now;
            this.SerializedInput = serializedInput;
            this.SerializedOutput = null;
            this.FailureDetails = null;
            this.History.Clear();
        }

        public void Clear()
        {
            this.Exists = false;
            this.History.Clear();
            this.Inbox.Clear();
            this.ChildInstanceIds.Clear();
            this.IsProcessing = false;
        }

        public OrchestrationMetadata ToMetadata(bool includeInputsAndOutputs, DataConverter dataConverter)
        {
            return new OrchestrationMetadata(this.Name, this.InstanceId)
            {
                CreatedAt = this.CreatedAt,
                LastUpdatedAt = this.LastUpdatedAt,
                RuntimeStatus = this.Status,
                SerializedInput = includeInputsAndOutputs ? this.SerializedInput : null,
                SerializedOutput = includeInputsAndOutputs ? this.SerializedOutput : null,
                SerializedCustomStatus = includeInputsAndOutputs ? this.SerializedCustomStatus : null,
                FailureDetails = includeInputsAndOutputs ? this.FailureDetails : null,
                DataConverter = includeInputsAndOutputs ? dataConverter : null,
                Tags = this.Tags is not null ? new Dictionary<string, string>(this.Tags) : null,
            };
        }
    }

    sealed class EntityStateEntry
    {
        public EntityStateEntry(EntityInstanceId entityId)
        {
            this.EntityId = entityId;
        }

        public object SyncRoot { get; } = new();

        public EntityInstanceId EntityId { get; }

        public string? State { get; set; }

        public DateTimeOffset LastModifiedTime { get; set; } = DateTimeOffset.UtcNow;

        public string? LockedBy { get; set; }

        public string? LockOwnerInstanceId { get; set; }

        public List<EntityInboxMessage> Inbox { get; } = [];

        public bool IsProcessing { get; set; }
    }

    internal enum EntityMessageKind
    {
        Signal,
        Call,
        LockRequest,
    }

    internal sealed record EntityInboxMessage(
        EntityMessageKind Kind,
        string RequestId,
        string? Operation,
        string? Input,
        string? ParentInstanceId,
        string? ParentExecutionId,
        IReadOnlyList<EntityInstanceId>? LockSet,
        int LockPosition,
        string? CriticalSectionId);
}

/// <summary>
/// Represents a native work item produced by <see cref="InMemoryDurableTaskBackend"/>.
/// </summary>
public sealed class InMemoryWorkItem
{
    InMemoryWorkItem(
        string completionToken,
        OrchestrationExecutionRequest? orchestrationRequest,
        ActivityExecutionRequest? activityRequest,
        EntityBatchRequest? entityBatchRequest,
        IReadOnlyList<InMemoryDurableTaskBackend.EntityInboxMessage>? entityBatchMessages,
        string? orchestrationSpanId = null,
        DateTimeOffset? orchestrationSpanStartTime = null)
    {
        this.CompletionToken = completionToken;
        this.OrchestrationRequest = orchestrationRequest;
        this.ActivityRequest = activityRequest;
        this.EntityBatchRequest = entityBatchRequest;
        this.EntityBatchMessages = entityBatchMessages;
        this.OrchestrationSpanId = orchestrationSpanId;
        this.OrchestrationSpanStartTime = orchestrationSpanStartTime;
    }

    /// <summary>
    /// Gets the completion token identifying this work item.
    /// </summary>
    public string CompletionToken { get; }

    /// <summary>
    /// Gets the orchestration execution request, if this is an orchestration work item.
    /// </summary>
    public OrchestrationExecutionRequest? OrchestrationRequest { get; }

    /// <summary>
    /// Gets the optional stored orchestration span ID for distributed tracing continuity.
    /// </summary>
    public string? OrchestrationSpanId { get; }

    /// <summary>
    /// Gets the optional stored orchestration span start time for distributed tracing continuity.
    /// </summary>
    public DateTimeOffset? OrchestrationSpanStartTime { get; }

    /// <summary>
    /// Gets the activity execution request, if this is an activity work item.
    /// </summary>
    public ActivityExecutionRequest? ActivityRequest { get; }

    /// <summary>
    /// Gets the entity batch request, if this is an entity work item.
    /// </summary>
    public EntityBatchRequest? EntityBatchRequest { get; }

    internal IReadOnlyList<InMemoryDurableTaskBackend.EntityInboxMessage>? EntityBatchMessages { get; }

    internal static InMemoryWorkItem ForOrchestration(
        string token,
        OrchestrationExecutionRequest request,
        string? spanId = null,
        DateTimeOffset? spanStartTime = null)
        => new(token, request, null, null, null, spanId, spanStartTime);

    internal static InMemoryWorkItem ForActivity(string token, ActivityExecutionRequest request)
        => new(token, null, request, null, null);

    internal static InMemoryWorkItem ForEntity(
        string token,
        EntityBatchRequest request,
        IReadOnlyList<InMemoryDurableTaskBackend.EntityInboxMessage> messages)
        => new(token, null, null, request, messages);
}
