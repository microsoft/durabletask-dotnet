// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Actions;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Immutable request representing one orchestration execution turn for a worker or custom runtime.
/// </summary>
/// <param name="InstanceId">The orchestration instance ID.</param>
/// <param name="ExecutionId">The optional orchestration execution ID.</param>
/// <param name="PastEvents">Previously committed history events to replay.</param>
/// <param name="NewEvents">Newly arrived history events for this turn.</param>
/// <param name="Properties">Optional configuration properties for the orchestration context.</param>
/// <param name="EntityMessageReorderWindow">Optional entity message reorder window.</param>
public sealed record OrchestrationExecutionRequest(
    string InstanceId,
    string? ExecutionId,
    IReadOnlyList<HistoryEvent> PastEvents,
    IReadOnlyList<HistoryEvent> NewEvents,
    IReadOnlyDictionary<string, object?>? Properties = null,
    TimeSpan? EntityMessageReorderWindow = null);

/// <summary>
/// Immutable result produced by executing one orchestration turn.
/// </summary>
/// <param name="Actions">The new orchestrator actions emitted by this turn.</param>
/// <param name="CustomStatus">The optional serialized custom status.</param>
/// <param name="IsCompleted">A value indicating whether the orchestration task has completed or faulted.</param>
public sealed record OrchestrationExecutionResult(
    IReadOnlyList<OrchestratorAction> Actions,
    string? CustomStatus = null,
    bool IsCompleted = false);

/// <summary>
/// Immutable request representing one activity task invocation.
/// </summary>
/// <param name="OrchestrationInstance">The calling orchestration instance.</param>
/// <param name="Name">The activity name.</param>
/// <param name="Version">The optional activity version.</param>
/// <param name="TaskId">The scheduled task ID within the orchestration.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="Tags">Optional metadata tags.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
public sealed record ActivityExecutionRequest(
    OrchestrationInstance OrchestrationInstance,
    string Name,
    string? Version,
    int TaskId,
    string? Input = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    TraceContext? ParentTraceContext = null);

/// <summary>
/// Immutable result produced by executing one activity task.
/// </summary>
/// <param name="Result">Optional serialized output if the activity succeeded.</param>
/// <param name="FailureDetails">Optional structured failure details if the activity failed.</param>
public sealed record ActivityExecutionResult(
    string? Result = null,
    TaskFailureDetails? FailureDetails = null);

/// <summary>
/// Tracks past and new history events and extracted metadata for an orchestration instance.
/// </summary>
public sealed class OrchestrationRuntimeState
{
    readonly List<HistoryEvent> pastEvents;
    readonly List<HistoryEvent> newEvents = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="OrchestrationRuntimeState"/> class.
    /// </summary>
    /// <param name="pastEvents">Previously committed history events.</param>
    public OrchestrationRuntimeState(IEnumerable<HistoryEvent>? pastEvents = null)
    {
        this.pastEvents = [];
        if (pastEvents is not null)
        {
            foreach (HistoryEvent historyEvent in pastEvents)
            {
                this.pastEvents.Add(historyEvent);
                this.InspectEvent(historyEvent);
            }
        }
    }

    /// <summary>
    /// Gets the previously committed history events.
    /// </summary>
    public IReadOnlyList<HistoryEvent> PastEvents => this.pastEvents;

    /// <summary>
    /// Gets the newly arrived history events for the current turn.
    /// </summary>
    public IReadOnlyList<HistoryEvent> NewEvents => this.newEvents;

    /// <summary>
    /// Gets the <see cref="ExecutionStartedEvent"/> for this orchestration, if present.
    /// </summary>
    public ExecutionStartedEvent? ExecutionStartedEvent { get; private set; }

    /// <summary>
    /// Gets the <see cref="ExecutionCompletedEvent"/> for this orchestration, if present.
    /// </summary>
    public ExecutionCompletedEvent? ExecutionCompletedEvent { get; private set; }

    /// <summary>
    /// Gets the orchestrator name, or an empty string if no start event has been observed.
    /// </summary>
    public string Name => this.ExecutionStartedEvent?.Name ?? string.Empty;

    /// <summary>
    /// Gets the orchestrator version, or an empty string if unset.
    /// </summary>
    public string Version => this.ExecutionStartedEvent?.Version ?? string.Empty;

    /// <summary>
    /// Gets the orchestration instance identity, if present.
    /// </summary>
    public OrchestrationInstance? OrchestrationInstance => this.ExecutionStartedEvent?.OrchestrationInstance;

    /// <summary>
    /// Gets the parent orchestration metadata, if this is a sub-orchestration.
    /// </summary>
    public ParentInstanceInfo? ParentInstance => this.ExecutionStartedEvent?.ParentInstance;

    /// <summary>
    /// Gets the orchestration tags, if present.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Tags => this.ExecutionStartedEvent?.Tags;

    /// <summary>
    /// Gets a value indicating whether this state has a valid <see cref="ExecutionStartedEvent"/>.
    /// </summary>
    public bool IsValid => this.ExecutionStartedEvent is not null;

    /// <summary>
    /// Appends a newly arrived history event for the current execution turn.
    /// </summary>
    /// <param name="historyEvent">The new history event.</param>
    public void AddEvent(HistoryEvent historyEvent)
    {
        Check.NotNull(historyEvent);
        this.newEvents.Add(historyEvent);
        this.InspectEvent(historyEvent);
    }

    /// <summary>
    /// Moves all current <see cref="NewEvents"/> into <see cref="PastEvents"/> and clears <see cref="NewEvents"/>.
    /// Used when advancing an extended session to a subsequent turn.
    /// </summary>
    public void CommitNewEvents()
    {
        if (this.newEvents.Count > 0)
        {
            this.pastEvents.AddRange(this.newEvents);
            this.newEvents.Clear();
        }
    }

    void InspectEvent(HistoryEvent historyEvent)
    {
        switch (historyEvent)
        {
            case ExecutionStartedEvent started:
                this.ExecutionStartedEvent = started;
                break;
            case ExecutionCompletedEvent completed:
                this.ExecutionCompletedEvent = completed;
                break;
        }
    }
}
