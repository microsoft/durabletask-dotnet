// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Native deterministic implementation of <see cref="TaskOrchestrationContext"/> with no external framework dependency.
/// </summary>
sealed partial class NativeTaskOrchestrationContext : TaskOrchestrationContext
{
    const int FakeTimerIdToSplitDecision = -100;
    const string FireAndForgetTag = "orchestration:fire-and-forget";

    readonly Dictionary<int, OpenTaskInfo> openTasks = [];
    readonly SortedDictionary<int, OrchestratorAction> orchestratorActionsMap = [];
    readonly SortedDictionary<int, OrchestratorAction> suspendedActionsMap = [];
    readonly Queue<HistoryEvent> eventsWhileSuspended = new();
    readonly Dictionary<string, IEventSource> externalEventSources = new(StringComparer.OrdinalIgnoreCase);
    readonly NamedQueue<string> externalEventBuffer = new();
    readonly List<HistoryEvent> carryoverEvents = [];
    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;
    readonly IExceptionPropertiesProvider? exceptionPropertiesProvider;

    int idCounter;
    int newGuidCounter;
    object? customStatus;
    object? deserializedInput;
    bool preserveUnprocessedEventsOnContinueAsNew;
    bool executionCompletedOrTerminated;
    ContinueAsNewState? continueAsNew;
    NativeTaskOrchestrationEntityFeature? entityFeature;

    /// <summary>
    /// Initializes a new instance of the <see cref="NativeTaskOrchestrationContext"/> class.
    /// </summary>
    public NativeTaskOrchestrationContext(
        TaskName name,
        OrchestrationInstance instance,
        string version,
        ParentOrchestrationInstance? parent,
        DurableTaskWorkerOptions options,
        ILoggerFactory loggerFactory,
        IReadOnlyDictionary<string, object?> properties,
        IExceptionPropertiesProvider? exceptionPropertiesProvider)
    {
        this.Name = name;
        this.OrchestrationInstance = Check.NotNull(instance);
        this.Version = version;
        this.Parent = parent;
        this.Options = Check.NotNull(options);
        this.loggerFactory = Check.NotNull(loggerFactory);
        this.Properties = Check.NotNull(properties);
        this.exceptionPropertiesProvider = exceptionPropertiesProvider;
        this.logger = this.CreateReplaySafeLogger("Microsoft.DurableTask");
    }

    /// <inheritdoc/>
    public override TaskName Name { get; }

    /// <inheritdoc/>
    public override string InstanceId => this.OrchestrationInstance.InstanceId;

    /// <inheritdoc/>
    public override ParentOrchestrationInstance? Parent { get; }

    /// <inheritdoc/>
    public override bool IsReplaying => this.IsReplayingInternal;

    /// <inheritdoc/>
    public override DateTime CurrentUtcDateTime => this.CurrentUtcDateTimeInternal;

    /// <inheritdoc/>
    public override string Version { get; }

    /// <inheritdoc/>
    public override IReadOnlyDictionary<string, object?> Properties { get; }

    /// <inheritdoc/>
    public override TaskOrchestrationEntityFeature Entities => this.entityFeature ??= new NativeTaskOrchestrationEntityFeature(this);

    internal OrchestrationInstance OrchestrationInstance { get; }

    internal DurableTaskWorkerOptions Options { get; }

    internal DataConverter DataConverter => this.Options.DataConverter;

    internal bool IsReplayingInternal { get; set; }

    internal DateTime CurrentUtcDateTimeInternal { get; set; }

    internal bool IsSuspended { get; private set; }

    internal bool HasOpenTasks => this.openTasks.Count > 0;

    internal bool HasContinueAsNew => this.continueAsNew is not null;

    internal IReadOnlyList<OrchestratorAction> PendingActions => [.. this.orchestratorActionsMap.Values];

    /// <inheritdoc/>
    protected override ILoggerFactory LoggerFactory => this.loggerFactory;

    internal void SetDeserializedInput(object? input)
    {
        this.deserializedInput = input;
    }

    internal void ClearPendingActions()
    {
        this.orchestratorActionsMap.Clear();
        this.continueAsNew = null;
        this.carryoverEvents.Clear();
    }

    internal void ClearPendingNonUnlockActions()
    {
        List<int> toRemove = this.orchestratorActionsMap
            .Where(static kvp => kvp.Value is not SendEntityUnlockAction)
            .Select(static kvp => kvp.Key)
            .ToList();
        foreach (int key in toRemove)
        {
            this.orchestratorActionsMap.Remove(key);
        }

        this.continueAsNew = null;
        this.carryoverEvents.Clear();
    }

    internal string? GetSerializedCustomStatus()
    {
        return this.DataConverter.Serialize(this.customStatus);
    }

    /// <inheritdoc/>
    public override T GetInput<T>() => (T)this.deserializedInput!;

    /// <inheritdoc/>
    public override async Task<T> CallActivityAsync<T>(
        TaskName name,
        object? input = null,
        TaskOptions? options = null)
    {
        if (input is TaskOptions && options is null)
        {
            throw new ArgumentException(
                $"A {nameof(TaskOptions)} value was provided for the activity input but no value was provided for"
                + $" {nameof(options)}. Did you actually mean to provide a {nameof(TaskOptions)} value for the"
                + $" {nameof(options)} parameter?",
                nameof(input));
        }

        string requestedVersion = options?.Version is TaskVersion explicitVersion
            ? explicitVersion.Version ?? string.Empty
            : this.Version;

        IReadOnlyDictionary<string, string>? tags = options?.Tags is { Count: > 0 } t
            ? new Dictionary<string, string>(t)
            : null;

        if (options?.Retry?.Policy is RetryPolicy policy)
        {
            return await this.InvokeWithRetryPolicyAsync(
                () => this.ScheduleActivityOnceAsync<T>(name.Name, requestedVersion, input, tags),
                policy);
        }

        if (options?.Retry?.Handler is AsyncRetryHandler handler)
        {
            return await this.InvokeWithCustomRetryHandlerAsync(
                () => this.ScheduleActivityOnceAsync<T>(name.Name, requestedVersion, input, tags),
                name.Name,
                handler,
                CancellationToken.None);
        }

        return await this.ScheduleActivityOnceAsync<T>(name.Name, requestedVersion, input, tags);
    }

    /// <inheritdoc/>
    public override async Task<TResult> CallSubOrchestratorAsync<TResult>(
        TaskName orchestratorName,
        object? input = null,
        TaskOptions? options = null)
    {
        string? explicitInstanceId = options is SubOrchestrationOptions derived ? derived.InstanceId : null;
        string instanceId = explicitInstanceId ?? this.NewGuid().ToString("N");
        string version = options?.Version is { } v ? v.Version : this.GetDefaultVersion();

        Check.NotEntity(instanceId);

        if (this.entityFeature is not null
            && !this.entityFeature.ValidateSubOrchestrationTransition(out string? errorMsg))
        {
            throw new InvalidOperationException(errorMsg);
        }

        IReadOnlyDictionary<string, string>? tags = options?.Tags is { Count: > 0 } t
            ? new Dictionary<string, string>(t)
            : null;

        if (options?.Retry?.Policy is RetryPolicy policy)
        {
            return await this.InvokeWithRetryPolicyAsync(
                () => this.ScheduleSubOrchestrationOnceAsync<TResult>(orchestratorName.Name, version, instanceId, input, tags),
                policy);
        }

        if (options?.Retry?.Handler is AsyncRetryHandler handler)
        {
            return await this.InvokeWithCustomRetryHandlerAsync(
                () => this.ScheduleSubOrchestrationOnceAsync<TResult>(orchestratorName.Name, version, instanceId, input, tags),
                orchestratorName.Name,
                handler,
                CancellationToken.None);
        }

        return await this.ScheduleSubOrchestrationOnceAsync<TResult>(orchestratorName.Name, version, instanceId, input, tags);
    }

    /// <inheritdoc/>
    public override async Task CreateTimer(DateTime fireAt, CancellationToken cancellationToken)
    {
        DateTime finalFireAtUtc = fireAt.Kind == DateTimeKind.Utc ? fireAt : fireAt.ToUniversalTime();
        TimeSpan maximumTimerInterval = this.Options.MaximumTimerInterval;
        TimeSpan remainingTime = finalFireAtUtc.Subtract(this.CurrentUtcDateTime);

        while (remainingTime > maximumTimerInterval && !cancellationToken.IsCancellationRequested)
        {
            DateTime nextFireAt = this.CurrentUtcDateTime.Add(maximumTimerInterval);
            await this.CreateSingleTimerAsync(nextFireAt, cancellationToken);
            remainingTime = finalFireAtUtc.Subtract(this.CurrentUtcDateTime);
        }

        await this.CreateSingleTimerAsync(finalFireAtUtc, cancellationToken);
    }

    /// <inheritdoc/>
    public override Task<T> WaitForExternalEvent<T>(string eventName, CancellationToken cancellationToken = default)
    {
        EventTaskCompletionSource<T> eventSource = new();

        if (this.externalEventSources.TryGetValue(eventName, out IEventSource? existing))
        {
            if (existing.EventType != typeof(T))
            {
                throw new ArgumentException("Events with the same name must have the same type argument. Expected"
                    + $" {existing.EventType.FullName} but was requested {typeof(T).FullName}.");
            }

            eventSource.Next = existing;
        }

        this.externalEventSources[eventName] = eventSource;

        if (this.externalEventBuffer.TryTake(eventName, out string? bufferedEvent))
        {
            this.CompleteExternalEvent(eventName, bufferedEvent);
        }

        if (cancellationToken.CanBeCanceled && !eventSource.Task.IsCompleted)
        {
            CancellationTokenRegistration registration = cancellationToken.Register(
                () => eventSource.TrySetCanceled(cancellationToken));

            _ = eventSource.Task.ContinueWith(
                static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
                registration,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return eventSource.Task;
    }

    /// <inheritdoc/>
    public override void SendEvent(string instanceId, string eventName, object eventData)
    {
        Check.NotNullOrEmpty(instanceId);
        Check.NotNullOrEmpty(eventName);
        Check.NotEntity(instanceId);

        string? serializedData = this.DataConverter.Serialize(eventData);
        this.EmitSendEvent(new OrchestrationInstance(instanceId), eventName, serializedData);
    }

    /// <inheritdoc/>
    public override void SetCustomStatus(object? customStatus)
    {
        this.customStatus = customStatus;
    }

    /// <inheritdoc/>
    public override void ContinueAsNew(object? newInput = null, bool preserveUnprocessedEvents = true)
    {
        this.ContinueAsNew(new ContinueAsNewOptions
        {
            NewInput = newInput,
            PreserveUnprocessedEvents = preserveUnprocessedEvents,
        });
    }

    /// <inheritdoc/>
    public override void ContinueAsNew(ContinueAsNewOptions options)
    {
        Check.NotNull(options);

        this.preserveUnprocessedEventsOnContinueAsNew = options.PreserveUnprocessedEvents;

        string? serializedInput = this.DataConverter.Serialize(options.NewInput);
        string? newVersion = !string.IsNullOrWhiteSpace(options.NewVersion) ? options.NewVersion : null;
        this.continueAsNew = new ContinueAsNewState(serializedInput, newVersion);

        if (options.PreserveUnprocessedEvents)
        {
            foreach ((string eventName, string eventPayload) in this.externalEventBuffer.TakeAll())
            {
                this.EmitSendEvent(new OrchestrationInstance(this.InstanceId), eventName, eventPayload);
            }
        }
    }

    /// <inheritdoc/>
    public override Guid NewGuid()
    {
        static void SwapByteArrayValues(byte[] byteArray)
        {
            SwapByteArrayElements(byteArray, 0, 3);
            SwapByteArrayElements(byteArray, 1, 2);
            SwapByteArrayElements(byteArray, 4, 5);
            SwapByteArrayElements(byteArray, 6, 7);
        }

        static void SwapByteArrayElements(byte[] byteArray, int left, int right)
        {
            (byteArray[right], byteArray[left]) = (byteArray[left], byteArray[right]);
        }

        const string DnsNamespaceValue = "9e952958-5e33-4daf-827f-2fa12937b875";
        const int DeterministicGuidVersion = 5;

        Guid namespaceValueGuid = Guid.Parse(DnsNamespaceValue);

        string guidNameValue = string.Concat(
            this.InstanceId,
            "_",
            this.CurrentUtcDateTime.ToString("o"),
            "_",
            this.newGuidCounter.ToString(CultureInfo.InvariantCulture));

        this.newGuidCounter++;

        byte[] nameByteArray = Encoding.UTF8.GetBytes(guidNameValue);
        byte[] namespaceValueByteArray = namespaceValueGuid.ToByteArray();
        SwapByteArrayValues(namespaceValueByteArray);

        byte[] combined = new byte[namespaceValueByteArray.Length + nameByteArray.Length];
        Buffer.BlockCopy(namespaceValueByteArray, 0, combined, 0, namespaceValueByteArray.Length);
        Buffer.BlockCopy(nameByteArray, 0, combined, namespaceValueByteArray.Length, nameByteArray.Length);

#pragma warning disable CA5350 // Do Not Use Weak Cryptographic Algorithms -- deterministic UUIDv5, not cryptography
        byte[] hashByteArray = SHA1.HashData(combined);
#pragma warning restore CA5350

        byte[] newGuidByteArray = new byte[16];
        Array.Copy(hashByteArray, 0, newGuidByteArray, 0, 16);

        newGuidByteArray[6] = (byte)((newGuidByteArray[6] & 0x0F) | (DeterministicGuidVersion << 4));
        newGuidByteArray[8] = (byte)((newGuidByteArray[8] & 0x3F) | 0x80);

        SwapByteArrayValues(newGuidByteArray);
        return new Guid(newGuidByteArray);
    }

    internal void ExitCriticalSectionIfNeeded()
    {
        this.entityFeature?.ExitCriticalSection();
    }

    internal void HandleTaskScheduledEvent(TaskScheduledEvent scheduledEvent)
    {
        int taskId = scheduledEvent.EventId;
        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action))
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled an activity task with sequence ID {taskId} and name "
                + $"'{scheduledEvent.Name}' (version '{scheduledEvent.Version}'), but the current replay execution hasn't "
                + "scheduled this task.");
        }

        if (action is not ScheduleTaskAction currentReplayAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled an activity task with sequence number {taskId} named "
                + $"'{scheduledEvent.Name}', but the current orchestration replay instead produced a "
                + $"{action.GetType().Name} action with this sequence number.");
        }

        if (!string.Equals(scheduledEvent.Name, currentReplayAction.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled an activity task with sequence number {taskId} "
                + $"named '{scheduledEvent.Name}', but the current orchestration replay instead scheduled an activity "
                + $"task named '{currentReplayAction.Name}'.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleTaskCompletedEvent(TaskCompletedEvent completedEvent)
    {
        int taskId = completedEvent.TaskScheduledId;
        if (this.openTasks.Remove(taskId, out OpenTaskInfo? info))
        {
            info.Result.TrySetResult(completedEvent.Result);
        }
    }

    internal void HandleTaskFailedEvent(TaskFailedEvent failedEvent)
    {
        int taskId = failedEvent.TaskScheduledId;
        if (this.openTasks.Remove(taskId, out OpenTaskInfo? info))
        {
            TaskFailureDetails details = failedEvent.FailureDetails
                ?? new TaskFailureDetails("(unknown)", "Activity task failed.", null, null, null);
            TaskFailedException exception = new(info.Name ?? string.Empty, taskId, details);
            info.Result.TrySetException(exception);
        }
    }

    internal void HandleSubOrchestrationCreatedEvent(SubOrchestrationInstanceCreatedEvent createdEvent)
    {
        int taskId = createdEvent.EventId;
        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action))
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a sub-orchestration task with sequence ID {taskId} "
                + $"and name '{createdEvent.Name}' (version '{createdEvent.Version}', instance ID '{createdEvent.InstanceId}'), "
                + "but the current replay execution hasn't scheduled this task.");
        }

        if (action is not CreateSubOrchestrationAction currentReplayAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a sub-orchestration task with sequence ID {taskId} "
                + $"and name '{createdEvent.Name}', but the current orchestration replay instead produced a "
                + $"{action.GetType().Name} action at this sequence number.");
        }

        if (!string.Equals(createdEvent.Name, currentReplayAction.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a sub-orchestration task with sequence ID {taskId} "
                + $"and name '{createdEvent.Name}', but the current orchestration replay instead scheduled "
                + $"'{currentReplayAction.Name}'.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleSubOrchestrationCompletedEvent(SubOrchestrationInstanceCompletedEvent completedEvent)
    {
        int taskId = completedEvent.TaskScheduledId;
        if (this.openTasks.Remove(taskId, out OpenTaskInfo? info))
        {
            info.Result.TrySetResult(completedEvent.Result);
        }
    }

    internal void HandleSubOrchestrationFailedEvent(SubOrchestrationInstanceFailedEvent failedEvent)
    {
        int taskId = failedEvent.TaskScheduledId;
        if (this.openTasks.Remove(taskId, out OpenTaskInfo? info))
        {
            TaskFailureDetails details = failedEvent.FailureDetails
                ?? new TaskFailureDetails("(unknown)", "Sub-orchestration failed.", null, null, null);
            TaskFailedException exception = new(info.Name ?? string.Empty, taskId, details);
            info.Result.TrySetException(exception);
        }
    }

    internal void HandleTimerCreatedEvent(TimerCreatedEvent timerCreatedEvent)
    {
        int taskId = timerCreatedEvent.EventId;
        if (taskId == FakeTimerIdToSplitDecision)
        {
            return;
        }

        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action))
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a timer task with sequence number {taskId}, "
                + "but the current replay execution hasn't scheduled this task.");
        }

        if (action is not CreateTimerAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a timer task with sequence number {taskId}, "
                + $"but the current orchestration replay instead produced a {action.GetType().Name} action.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleTimerFiredEvent(TimerFiredEvent timerFiredEvent)
    {
        int taskId = timerFiredEvent.TimerId;
        if (this.openTasks.Remove(taskId, out OpenTaskInfo? info))
        {
            info.Result.TrySetResult(null);
        }
    }

    internal void HandleEventSentEvent(EventSentEvent eventSentEvent)
    {
        int taskId = eventSentEvent.EventId;
        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action))
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a send-event action with sequence ID {taskId} "
                + $"and name '{eventSentEvent.Name}', but the current replay execution hasn't scheduled this action.");
        }

        if (action is not SendEventAction currentReplayAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a send-event action with sequence ID {taskId} "
                + $"and name '{eventSentEvent.Name}', but the current replay instead produced {action.GetType().Name}.");
        }

        if (!string.Equals(eventSentEvent.Name, currentReplayAction.EventName, StringComparison.OrdinalIgnoreCase))
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution of this orchestration scheduled a send-event action with sequence ID {taskId} "
                + $"named '{eventSentEvent.Name}', but the current replay scheduled '{currentReplayAction.EventName}'.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleEventRaisedEvent(EventRaisedEvent eventRaisedEvent)
    {
        if (this.HasContinueAsNew)
        {
            if (this.preserveUnprocessedEventsOnContinueAsNew)
            {
                this.carryoverEvents.Add(eventRaisedEvent);
            }

            return;
        }

        this.CompleteExternalEvent(eventRaisedEvent.Name, eventRaisedEvent.Input);
    }

    internal void HandleEntityOperationSignaledEvent(EntityOperationSignaledEvent signaledEvent)
    {
        int taskId = signaledEvent.EventId;
        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action)
            || action is not SendEntityOperationSignalAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution signaled entity operation '{signaledEvent.Operation}' at sequence ID {taskId}, "
                + "which does not match the current orchestration replay.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleEntityOperationCalledEvent(EntityOperationCalledEvent calledEvent)
    {
        int taskId = calledEvent.EventId;
        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action)
            || action is not SendEntityOperationCallAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution called entity operation '{calledEvent.Operation}' at sequence ID {taskId}, "
                + "which does not match the current orchestration replay.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleEntityLockRequestedEvent(EntityLockRequestedEvent lockEvent)
    {
        int taskId = lockEvent.EventId;
        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action)
            || action is not SendEntityLockRequestAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution requested entity locks at sequence ID {taskId}, "
                + "which does not match the current orchestration replay.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleEntityUnlockSentEvent(EntityUnlockSentEvent unlockEvent)
    {
        int taskId = unlockEvent.EventId;
        if (!this.orchestratorActionsMap.TryGetValue(taskId, out OrchestratorAction? action)
            || action is not SendEntityUnlockAction)
        {
            throw new NonDeterministicOrchestrationException(
                taskId,
                $"A previous execution released an entity lock at sequence ID {taskId}, "
                + "which does not match the current orchestration replay.");
        }

        this.orchestratorActionsMap.Remove(taskId);
    }

    internal void HandleEntityLockGrantedEvent(EntityLockGrantedEvent grantedEvent)
    {
        this.EnsureEntityFeature().HandleLockGranted(grantedEvent);
    }

    internal void HandleEntityOperationCompletedEvent(EntityOperationCompletedEvent completedEvent)
    {
        this.EnsureEntityFeature().HandleOperationCompleted(completedEvent);
    }

    internal void HandleEntityOperationFailedEvent(EntityOperationFailedEvent failedEvent)
    {
        this.EnsureEntityFeature().HandleOperationFailed(failedEvent);
    }

    internal void HandleExecutionTerminatedEvent(ExecutionTerminatedEvent terminatedEvent)
    {
        this.CompleteOrchestration(
            OrchestrationRuntimeStatus.Terminated,
            result: terminatedEvent.Input,
            failureDetails: null);
    }

    internal void HandleEventWhileSuspended(HistoryEvent historyEvent)
    {
        if (historyEvent.EventType != HistoryEventType.ExecutionSuspended)
        {
            this.eventsWhileSuspended.Enqueue(historyEvent);
        }
    }

    internal void HandleExecutionSuspendedEvent()
    {
        this.IsSuspended = true;

        if (this.orchestratorActionsMap.Count > 0)
        {
            foreach (KeyValuePair<int, OrchestratorAction> pair in this.orchestratorActionsMap)
            {
                this.suspendedActionsMap[pair.Key] = pair.Value;
            }

            this.orchestratorActionsMap.Clear();
        }
    }

    internal void HandleExecutionResumedEvent(Action<HistoryEvent> eventProcessor)
    {
        this.IsSuspended = false;

        if (this.suspendedActionsMap.Count > 0)
        {
            foreach (KeyValuePair<int, OrchestratorAction> pair in this.suspendedActionsMap)
            {
                this.orchestratorActionsMap[pair.Key] = pair.Value;
            }

            this.suspendedActionsMap.Clear();
        }

        while (this.eventsWhileSuspended.Count > 0)
        {
            eventProcessor(this.eventsWhileSuspended.Dequeue());
        }
    }

    internal void CompleteOrchestration(
        OrchestrationRuntimeStatus status,
        string? result = null,
        TaskFailureDetails? failureDetails = null)
    {
        int id = this.idCounter++;
        CompleteOrchestrationAction completedAction;

        if (status == OrchestrationRuntimeStatus.Completed && this.continueAsNew is not null)
        {
#pragma warning disable CS0618 // ContinuedAsNew is the wire status for ContinueAsNew completions.
            OrchestrationRuntimeStatus continueStatus = OrchestrationRuntimeStatus.ContinuedAsNew;
#pragma warning restore CS0618
            completedAction = new CompleteOrchestrationAction(
                id,
                continueStatus,
                Result: this.continueAsNew.SerializedInput,
                FailureDetails: null,
                NewVersion: this.continueAsNew.NewVersion,
                CarryoverEvents: this.carryoverEvents.Count > 0 ? [.. this.carryoverEvents] : null);
        }
        else
        {
            if (this.executionCompletedOrTerminated)
            {
                return;
            }

            this.executionCompletedOrTerminated = true;

            IReadOnlyDictionary<string, string>? tags = null;
            if (this.continueAsNew is not null && status == OrchestrationRuntimeStatus.Failed)
            {
                tags = new Dictionary<string, string>
                {
                    ["orchestration:warning"] = "Continue as new called for a failed orchestration, orchestration will complete.",
                };
            }

            completedAction = new CompleteOrchestrationAction(
                id,
                status,
                Result: result,
                FailureDetails: failureDetails,
                Tags: tags);
        }

        this.orchestratorActionsMap[id] = completedAction;
    }

    internal void FailOrchestration(Exception failure)
    {
        Check.NotNull(failure);

        IDictionary<string, object?>? properties = this.exceptionPropertiesProvider?.GetExceptionProperties(failure);
        TaskFailureDetails failureDetails = TaskFailureDetails.FromException(
            failure,
            properties,
            isNonRetriable: failure is NonDeterministicOrchestrationException);

        this.CompleteOrchestration(
            OrchestrationRuntimeStatus.Failed,
            result: failure.Message,
            failureDetails: failureDetails);
    }

    void EmitSendEvent(OrchestrationInstance target, string eventName, string? serializedData)
    {
        int id = this.idCounter++;
        this.orchestratorActionsMap[id] = new SendEventAction(id, target, eventName, serializedData);
    }

    void EmitEntityOperationSignal(
        EntityInstanceId target,
        string operationName,
        string requestId,
        string? serializedInput,
        DateTimeOffset? scheduledTime)
    {
        int id = this.idCounter++;
        this.orchestratorActionsMap[id] = new SendEntityOperationSignalAction(
            id,
            target,
            operationName,
            requestId,
            serializedInput,
            scheduledTime);
    }

    void EmitEntityOperationCall(
        EntityInstanceId target,
        string operationName,
        string requestId,
        string? serializedInput,
        DateTimeOffset? scheduledTime,
        string? criticalSectionId = null)
    {
        int id = this.idCounter++;
        this.orchestratorActionsMap[id] = new SendEntityOperationCallAction(
            id,
            target,
            operationName,
            requestId,
            this.InstanceId,
            this.OrchestrationInstance.ExecutionId,
            serializedInput,
            scheduledTime)
        {
            CriticalSectionId = criticalSectionId,
        };
    }

    void EmitEntityLockRequest(string criticalSectionId, IReadOnlyList<EntityInstanceId> lockSet)
    {
        int id = this.idCounter++;
        this.orchestratorActionsMap[id] = new SendEntityLockRequestAction(
            id,
            criticalSectionId,
            lockSet,
            Position: 0,
            this.InstanceId)
        {
            ParentExecutionId = this.OrchestrationInstance.ExecutionId,
        };
    }

    void EmitEntityUnlock(string criticalSectionId, EntityInstanceId targetEntity)
    {
        int id = this.idCounter++;
        this.orchestratorActionsMap[id] = new SendEntityUnlockAction(
            id,
            criticalSectionId,
            targetEntity,
            this.InstanceId)
        {
            ParentExecutionId = this.OrchestrationInstance.ExecutionId,
        };
    }

    NativeTaskOrchestrationEntityFeature EnsureEntityFeature()
    {
        return this.entityFeature ??= new NativeTaskOrchestrationEntityFeature(this);
    }

    async Task<T> ScheduleActivityOnceAsync<T>(
        string name,
        string version,
        object? input,
        IReadOnlyDictionary<string, string>? tags)
    {
        int id = this.idCounter++;
        string? serializedInput = this.DataConverter.Serialize(input);
        this.orchestratorActionsMap[id] = new ScheduleTaskAction(id, name, version, serializedInput, tags);

        TaskCompletionSource<string?> tcs = new();
        this.openTasks[id] = new OpenTaskInfo(name, version, tcs);

        string? serializedResult = await tcs.Task;
        return this.DataConverter.Deserialize<T>(serializedResult)!;
    }

    async Task<TResult> ScheduleSubOrchestrationOnceAsync<TResult>(
        string name,
        string version,
        string instanceId,
        object? input,
        IReadOnlyDictionary<string, string>? tags)
    {
        int id = this.idCounter++;
        string? serializedInput = this.DataConverter.Serialize(input);
        this.orchestratorActionsMap[id] = new CreateSubOrchestrationAction(
            id,
            instanceId,
            name,
            version,
            serializedInput,
            tags);

        if (tags is not null
            && tags.TryGetValue(FireAndForgetTag, out string? flag)
            && string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
        {
            return default!;
        }

        TaskCompletionSource<string?> tcs = new();
        this.openTasks[id] = new OpenTaskInfo(name, version, tcs);

        string? serializedResult = await tcs.Task;
        return this.DataConverter.Deserialize<TResult>(serializedResult)!;
    }

    async Task CreateSingleTimerAsync(DateTime fireAtUtc, CancellationToken cancellationToken)
    {
        int id = this.idCounter++;
        DateTimeOffset fireAtOffset = new(DateTime.SpecifyKind(fireAtUtc, DateTimeKind.Utc));
        this.orchestratorActionsMap[id] = new CreateTimerAction(id, fireAtOffset);

        TaskCompletionSource<string?> tcs = new();
        this.openTasks[id] = new OpenTaskInfo(Name: null, Version: null, tcs);

        CancellationTokenRegistration registration = default;
        if (cancellationToken.CanBeCanceled)
        {
            registration = cancellationToken.Register(() =>
            {
                if (tcs.TrySetCanceled(cancellationToken))
                {
                    this.openTasks.Remove(id);
                }
            });
        }

        try
        {
            await tcs.Task;
        }
        finally
        {
            registration.Dispose();
        }
    }

    async Task<T> InvokeWithRetryPolicyAsync<T>(Func<Task<T>> action, RetryPolicy policy)
    {
        DateTime firstAttempt = this.CurrentUtcDateTime;
        TaskFailedException? lastException = null;

        for (int retryCount = 0; retryCount < policy.MaxNumberOfAttempts; retryCount++)
        {
            try
            {
                return await action();
            }
            catch (TaskFailedException ex)
            {
                if (ex.FailureDetails.IsNonRetriable)
                {
                    throw;
                }

                lastException = ex;
            }

            bool isLastRetry = retryCount + 1 == policy.MaxNumberOfAttempts;
            if (isLastRetry)
            {
                break;
            }

            bool shouldRetry = true;
            if (policy.HandleFailure is not null)
            {
                try
                {
                    shouldRetry = policy.HandleFailure(lastException.FailureDetails);
                }
                catch
                {
                    shouldRetry = false;
                }
            }

            if (!shouldRetry)
            {
                break;
            }

            DateTime retryExpiration = policy.RetryTimeout != Timeout.InfiniteTimeSpan
                ? firstAttempt.Add(policy.RetryTimeout)
                : DateTime.MaxValue;

            if (this.CurrentUtcDateTime >= retryExpiration)
            {
                break;
            }

            double nextDelayMs = policy.FirstRetryInterval.TotalMilliseconds
                * Math.Pow(policy.BackoffCoefficient, retryCount);
            TimeSpan maxInterval = policy.MaxRetryInterval == Timeout.InfiniteTimeSpan
                ? TimeSpan.MaxValue
                : policy.MaxRetryInterval;
            TimeSpan nextDelay = nextDelayMs < maxInterval.TotalMilliseconds
                ? TimeSpan.FromMilliseconds(nextDelayMs)
                : maxInterval;

            if (nextDelay <= TimeSpan.Zero)
            {
                break;
            }

            await this.CreateTimer(this.CurrentUtcDateTime.Add(nextDelay), CancellationToken.None);
        }

        ExceptionDispatchInfo.Capture(lastException!).Throw();
        throw lastException!;
    }

    async Task<T> InvokeWithCustomRetryHandlerAsync<T>(
        Func<Task<T>> action,
        string taskName,
        AsyncRetryHandler retryHandler,
        CancellationToken cancellationToken)
    {
        DateTime startTime = this.CurrentUtcDateTime;
        int failureCount = 0;

        while (true)
        {
            try
            {
                return await action();
            }
            catch (TaskFailedException ex)
            {
                if (ex.FailureDetails.IsNonRetriable)
                {
                    throw;
                }

                failureCount++;

                this.logger.RetryingTask(
                    this.InstanceId,
                    taskName,
                    attempt: failureCount);

                RetryContext retryContext = new(
                    this,
                    failureCount,
                    ex.FailureDetails,
                    this.CurrentUtcDateTime.Subtract(startTime),
                    cancellationToken);

                bool keepRetrying = await retryHandler(retryContext);
                if (!keepRetrying)
                {
                    throw;
                }

                if (failureCount == int.MaxValue)
                {
                    throw;
                }
            }
        }
    }

    void CompleteExternalEvent(string eventName, string? rawEventPayload)
    {
        Dictionary<Type, object?>? deserializedValues = null;
        while (this.externalEventSources.TryGetValue(eventName, out IEventSource? waiter))
        {
            IEventSource? next = waiter.Next;
            if (next is null)
            {
                this.externalEventSources.Remove(eventName);
            }
            else
            {
                this.externalEventSources[eventName] = next;
            }

            deserializedValues ??= [];
            if (!deserializedValues.TryGetValue(waiter.EventType, out object? value))
            {
                value = this.DataConverter.Deserialize(rawEventPayload, waiter.EventType);
                deserializedValues[waiter.EventType] = value;
            }

            if (waiter.TrySetResult(value))
            {
                return;
            }
        }

        if (this.preserveUnprocessedEventsOnContinueAsNew)
        {
            this.EmitSendEvent(new OrchestrationInstance(this.InstanceId), eventName, rawEventPayload);
        }
        else if (rawEventPayload is not null || !this.HasContinueAsNew)
        {
            this.externalEventBuffer.Add(eventName, rawEventPayload!);
        }
    }

    string GetDefaultVersion()
    {
        return this.Options.Versioning?.DefaultVersion ?? string.Empty;
    }

    sealed record OpenTaskInfo(string? Name, string? Version, TaskCompletionSource<string?> Result);

    sealed record ContinueAsNewState(string? SerializedInput, string? NewVersion);
}
