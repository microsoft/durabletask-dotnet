// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.History;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Deterministic native .NET execution engine for <see cref="ITaskOrchestrator"/> implementations.
/// Replays past history events and processes newly arrived events to produce immutable orchestrator actions.
/// </summary>
public sealed class TaskOrchestrationExecutor
{
    [ThreadStatic]
    static bool isOrchestratorThread;

    readonly OrchestrationRuntimeState runtimeState;
    readonly ITaskOrchestrator orchestrator;
    readonly DurableTaskWorkerOptions options;
    readonly ILoggerFactory loggerFactory;
    readonly ILogger logger;
    readonly IReadOnlyDictionary<string, object?> properties;
    readonly IExceptionPropertiesProvider? exceptionPropertiesProvider;
    readonly SynchronousTaskScheduler decisionScheduler = new();

    NativeTaskOrchestrationContext? context;
    Task<string?>? executionTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskOrchestrationExecutor"/> class.
    /// </summary>
    /// <param name="runtimeState">The orchestration runtime state containing past and new history events.</param>
    /// <param name="orchestrator">The orchestrator implementation to execute.</param>
    /// <param name="options">Optional worker options.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="properties">Optional orchestration context properties.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    public TaskOrchestrationExecutor(
        OrchestrationRuntimeState runtimeState,
        ITaskOrchestrator orchestrator,
        DurableTaskWorkerOptions? options = null,
        ILoggerFactory? loggerFactory = null,
        IReadOnlyDictionary<string, object?>? properties = null,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
    {
        this.runtimeState = Check.NotNull(runtimeState);
        this.orchestrator = Check.NotNull(orchestrator);
        this.options = options ?? new DurableTaskWorkerOptions();
        this.loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        this.logger = Logs.CreateWorkerLogger(this.loggerFactory, "Orchestrations");
        this.properties = properties ?? new Dictionary<string, object?>();
        this.exceptionPropertiesProvider = exceptionPropertiesProvider;
    }

    /// <summary>
    /// Gets a value indicating whether the current thread is actively executing an orchestration turn.
    /// </summary>
    public static bool IsOrchestratorThread => isOrchestratorThread;

    /// <summary>
    /// Gets a value indicating whether the orchestration task has completed or faulted.
    /// </summary>
    public bool IsCompleted => this.executionTask is not null && (this.executionTask.IsCompleted || this.executionTask.IsFaulted);

    /// <summary>
    /// Executes the orchestration from the beginning of its history (<see cref="OrchestrationRuntimeState.PastEvents"/>
    /// followed by <see cref="OrchestrationRuntimeState.NewEvents"/>).
    /// </summary>
    /// <returns>The <see cref="OrchestrationExecutionResult"/> for this turn.</returns>
    public OrchestrationExecutionResult Execute()
    {
        return this.ExecuteCore(this.runtimeState.PastEvents, this.runtimeState.NewEvents);
    }

    /// <summary>
    /// Resumes an already-running extended-session orchestration with newly arrived history events.
    /// </summary>
    /// <param name="newEvents">The newly arrived history events for this turn.</param>
    /// <returns>The <see cref="OrchestrationExecutionResult"/> for this turn.</returns>
    public OrchestrationExecutionResult ExecuteNewEvents(IReadOnlyList<HistoryEvent> newEvents)
    {
        Check.NotNull(newEvents);
        this.context?.ClearPendingActions();
        this.runtimeState.CommitNewEvents();
        foreach (HistoryEvent historyEvent in newEvents)
        {
            this.runtimeState.AddEvent(historyEvent);
        }

        return this.ExecuteCore(Array.Empty<HistoryEvent>(), this.runtimeState.NewEvents);
    }

    OrchestrationExecutionResult ExecuteCore(
        IReadOnlyList<HistoryEvent> pastEvents,
        IReadOnlyList<HistoryEvent> newEvents)
    {
        SynchronizationContext? previousSyncContext = SynchronizationContext.Current;
        bool previousOrchestratorThread = isOrchestratorThread;

        try
        {
            SynchronizationContext.SetSynchronizationContext(new TaskOrchestrationSynchronizationContext(this.decisionScheduler));
            isOrchestratorThread = true;

            try
            {
                if (this.context is not null)
                {
                    this.context.IsReplayingInternal = true;
                }

                this.ProcessEvents(pastEvents, isReplaying: true);
                this.ProcessEvents(newEvents, isReplaying: false);

                if (this.context is not null && !this.context.HasOpenTasks && this.executionTask is not null && this.executionTask.IsCompleted)
                {
                    if (this.executionTask.IsFaulted)
                    {
                        Exception exception = this.executionTask.Exception?.InnerExceptions.FirstOrDefault()
                            ?? this.executionTask.Exception!;

                        if (!this.context.IsReplaying)
                        {
                            this.logger.OrchestrationFailed(exception, this.context.InstanceId, this.context.Name);
                        }

                        this.context.ExitCriticalSectionIfNeeded();
                        this.context.FailOrchestration(exception);
                    }
                    else
                    {
                        if (!this.context.IsReplaying)
                        {
                            this.logger.OrchestrationCompleted(this.context.InstanceId, this.context.Name);
                        }

                        this.context.ExitCriticalSectionIfNeeded();
                        this.context.CompleteOrchestration(
                            OrchestrationRuntimeStatus.Completed,
                            result: this.executionTask.Result);
                    }
                }
            }
            catch (NonDeterministicOrchestrationException ex)
            {
                if (this.context is not null)
                {
                    if (!this.context.IsReplaying)
                    {
                        this.logger.OrchestrationFailed(ex, this.context.InstanceId, this.context.Name);
                    }

                    this.context.ClearPendingNonUnlockActions();
                    this.context.ExitCriticalSectionIfNeeded();
                    this.context.FailOrchestration(ex);
                }
                else
                {
                    throw;
                }
            }

            return new OrchestrationExecutionResult(
                Actions: this.context?.PendingActions ?? [],
                CustomStatus: this.context?.GetSerializedCustomStatus(),
                IsCompleted: this.IsCompleted);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSyncContext);
            isOrchestratorThread = previousOrchestratorThread;
        }
    }

    void ProcessEvents(IReadOnlyList<HistoryEvent> events, bool isReplaying)
    {
        DateTime? pendingTimestampUtc = null;

        foreach (HistoryEvent historyEvent in events)
        {
            if (historyEvent is OrchestratorStartedEvent startedEvent)
            {
                DateTime utc = startedEvent.Timestamp.UtcDateTime;
                if (this.context is not null)
                {
                    this.context.CurrentUtcDateTimeInternal = utc;
                    this.context.IsReplayingInternal = isReplaying;
                }
                else
                {
                    pendingTimestampUtc = utc;
                }

                continue;
            }

            if (this.context is not null)
            {
                this.context.IsReplayingInternal = isReplaying;
            }

            this.ProcessEvent(historyEvent, isReplaying, pendingTimestampUtc);
            pendingTimestampUtc = null;
        }
    }

    void ProcessEvent(HistoryEvent historyEvent, bool isReplaying, DateTime? pendingTimestampUtc)
    {
        if (this.context is not null
            && this.context.IsSuspended
            && historyEvent.EventType is not (HistoryEventType.ExecutionResumed or HistoryEventType.ExecutionTerminated))
        {
            this.context.HandleEventWhileSuspended(historyEvent);
            return;
        }

        switch (historyEvent)
        {
            case ExecutionStartedEvent started:
                this.StartOrchestration(started, isReplaying, pendingTimestampUtc);
                break;
            case ExecutionTerminatedEvent terminated:
                this.context?.ExitCriticalSectionIfNeeded();
                this.context?.HandleExecutionTerminatedEvent(terminated);
                break;
            case ExecutionSuspendedEvent:
                this.context?.HandleExecutionSuspendedEvent();
                break;
            case ExecutionResumedEvent:
                this.context?.HandleExecutionResumedEvent(e => this.ProcessEvent(e, isReplaying, pendingTimestampUtc: null));
                break;
            case TaskScheduledEvent scheduled:
                this.context?.HandleTaskScheduledEvent(scheduled);
                break;
            case TaskCompletedEvent completed:
                this.context?.HandleTaskCompletedEvent(completed);
                break;
            case TaskFailedEvent failed:
                this.context?.HandleTaskFailedEvent(failed);
                break;
            case SubOrchestrationInstanceCreatedEvent subCreated:
                this.context?.HandleSubOrchestrationCreatedEvent(subCreated);
                break;
            case SubOrchestrationInstanceCompletedEvent subCompleted:
                this.context?.HandleSubOrchestrationCompletedEvent(subCompleted);
                break;
            case SubOrchestrationInstanceFailedEvent subFailed:
                this.context?.HandleSubOrchestrationFailedEvent(subFailed);
                break;
            case TimerCreatedEvent timerCreated:
                this.context?.HandleTimerCreatedEvent(timerCreated);
                break;
            case TimerFiredEvent timerFired:
                this.context?.HandleTimerFiredEvent(timerFired);
                break;
            case EventSentEvent eventSent:
                this.context?.HandleEventSentEvent(eventSent);
                break;
            case EventRaisedEvent eventRaised:
                this.context?.HandleEventRaisedEvent(eventRaised);
                break;
            case EntityOperationSignaledEvent entitySignaled:
                this.context?.HandleEntityOperationSignaledEvent(entitySignaled);
                break;
            case EntityOperationCalledEvent entityCalled:
                this.context?.HandleEntityOperationCalledEvent(entityCalled);
                break;
            case EntityLockRequestedEvent entityLockRequested:
                this.context?.HandleEntityLockRequestedEvent(entityLockRequested);
                break;
            case EntityUnlockSentEvent entityUnlockSent:
                this.context?.HandleEntityUnlockSentEvent(entityUnlockSent);
                break;
            case EntityLockGrantedEvent entityLockGranted:
                this.context?.HandleEntityLockGrantedEvent(entityLockGranted);
                break;
            case EntityOperationCompletedEvent entityCompleted:
                this.context?.HandleEntityOperationCompletedEvent(entityCompleted);
                break;
            case EntityOperationFailedEvent entityFailed:
                this.context?.HandleEntityOperationFailedEvent(entityFailed);
                break;
            case OrchestratorCompletedEvent:
            case ExecutionCompletedEvent:
            case ContinueAsNewEvent:
            case GenericEvent:
            case HistoryStateEvent:
            case ExecutionRewoundEvent:
                break;
        }
    }

    void StartOrchestration(ExecutionStartedEvent started, bool isReplaying, DateTime? pendingTimestampUtc)
    {
        OrchestrationInstance instance = started.OrchestrationInstance
            ?? new OrchestrationInstance(string.Empty);
        ParentOrchestrationInstance? parent = started.ParentInstance is { OrchestrationInstance: { } parentInst } p
            ? new ParentOrchestrationInstance(new TaskName(p.Name ?? string.Empty), parentInst.InstanceId)
            : null;

        this.context = new NativeTaskOrchestrationContext(
            new TaskName(started.Name),
            instance,
            started.Version ?? string.Empty,
            parent,
            this.options,
            this.loggerFactory,
            this.properties,
            this.exceptionPropertiesProvider)
        {
            IsReplayingInternal = isReplaying,
            CurrentUtcDateTimeInternal = pendingTimestampUtc ?? started.Timestamp.UtcDateTime,
        };

        object? deserializedInput = this.options.DataConverter.Deserialize(started.Input, this.orchestrator.InputType);
        this.context.SetDeserializedInput(deserializedInput);

        if (!isReplaying)
        {
            this.logger.OrchestrationStarted(instance.InstanceId, this.context.Name);
        }

        this.executionTask = this.RunOrchestratorAsync(this.context, deserializedInput);
    }

    async Task<string?> RunOrchestratorAsync(NativeTaskOrchestrationContext orchestrationContext, object? input)
    {
        object? output = await this.orchestrator.RunAsync(orchestrationContext, input);
        return this.options.DataConverter.Serialize(output);
    }
}
