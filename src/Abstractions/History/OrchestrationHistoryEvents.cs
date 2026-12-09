// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.History;

/// <summary>
/// Recorded when an orchestration execution starts.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Name">The orchestrator name.</param>
/// <param name="Version">The optional orchestrator version.</param>
/// <param name="Input">The optional serialized input.</param>
/// <param name="OrchestrationInstance">The orchestration instance identity.</param>
/// <param name="ParentInstance">Optional parent orchestration information for sub-orchestrations.</param>
/// <param name="ScheduledStartTimestamp">Optional scheduled start time.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
/// <param name="OrchestrationSpanId">Optional orchestration span ID.</param>
/// <param name="Tags">Optional metadata tags.</param>
public sealed record ExecutionStartedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string Name,
    string? Version = null,
    string? Input = null,
    OrchestrationInstance? OrchestrationInstance = null,
    ParentInstanceInfo? ParentInstance = null,
    DateTimeOffset? ScheduledStartTimestamp = null,
    TraceContext? ParentTraceContext = null,
    string? OrchestrationSpanId = null,
    IReadOnlyDictionary<string, string>? Tags = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.ExecutionStarted;
}

/// <summary>
/// Recorded when an orchestration execution completes.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="OrchestrationStatus">The terminal runtime status.</param>
/// <param name="Result">The optional serialized output.</param>
/// <param name="FailureDetails">Optional failure details if the orchestration failed.</param>
public sealed record ExecutionCompletedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    OrchestrationRuntimeStatus OrchestrationStatus,
    string? Result = null,
    TaskFailureDetails? FailureDetails = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.ExecutionCompleted;
}

/// <summary>
/// Recorded when an orchestration execution is terminated.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Input">Optional serialized termination reason or output.</param>
/// <param name="Recurse">A value indicating whether child sub-orchestrations are also terminated.</param>
public sealed record ExecutionTerminatedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string? Input = null,
    bool Recurse = false) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.ExecutionTerminated;
}

/// <summary>
/// Recorded when an orchestration execution is suspended.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Input">Optional suspension reason.</param>
public sealed record ExecutionSuspendedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string? Input = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.ExecutionSuspended;
}

/// <summary>
/// Recorded when a suspended orchestration execution is resumed.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Input">Optional resume reason.</param>
public sealed record ExecutionResumedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string? Input = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.ExecutionResumed;
}

/// <summary>
/// Recorded when a failed orchestration is rewound.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Reason">Optional rewind reason.</param>
/// <param name="ParentExecutionId">Optional parent execution ID for rewound sub-orchestrations.</param>
/// <param name="InstanceId">Optional instance ID for rewound sub-orchestrations.</param>
/// <param name="ParentTraceContext">Optional parent trace context.</param>
/// <param name="Name">Optional orchestrator name.</param>
/// <param name="Version">Optional orchestrator version.</param>
/// <param name="Input">Optional orchestrator input.</param>
/// <param name="ParentInstance">Optional parent instance info.</param>
/// <param name="Tags">Optional tags.</param>
public sealed record ExecutionRewoundEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string? Reason = null,
    string? ParentExecutionId = null,
    string? InstanceId = null,
    TraceContext? ParentTraceContext = null,
    string? Name = null,
    string? Version = null,
    string? Input = null,
    ParentInstanceInfo? ParentInstance = null,
    IReadOnlyDictionary<string, string>? Tags = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.ExecutionRewound;
}

/// <summary>
/// Recorded when an orchestrator replay turn begins.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The deterministic UTC timestamp for the turn.</param>
public sealed record OrchestratorStartedEvent(int EventId, DateTimeOffset Timestamp) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.OrchestratorStarted;
}

/// <summary>
/// Recorded when an orchestrator replay turn finishes.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
public sealed record OrchestratorCompletedEvent(int EventId, DateTimeOffset Timestamp) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.OrchestratorCompleted;
}

/// <summary>
/// Recorded when an orchestration continues as a new execution.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Input">The optional serialized input for the new execution.</param>
public sealed record ContinueAsNewEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string? Input = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.ContinueAsNew;
}

/// <summary>
/// Recorded when an event is sent from this orchestration to another instance.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="InstanceId">The target instance ID.</param>
/// <param name="Name">The event name.</param>
/// <param name="Input">The optional serialized event payload.</param>
public sealed record EventSentEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string InstanceId,
    string Name,
    string? Input = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EventSent;
}

/// <summary>
/// Recorded when an external event is delivered to this orchestration.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Name">The event name.</param>
/// <param name="Input">The optional serialized event payload.</param>
public sealed record EventRaisedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string Name,
    string? Input = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EventRaised;
}

/// <summary>
/// Recorded for generic diagnostic or extension history entries.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Data">Optional event data.</param>
public sealed record GenericEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string? Data = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.GenericEvent;
}

/// <summary>
/// Recorded to capture an orchestration state snapshot within history.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="OrchestrationState">The orchestration state snapshot.</param>
public sealed record HistoryStateEvent(
    int EventId,
    DateTimeOffset Timestamp,
    HistoryOrchestrationState OrchestrationState) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.HistoryState;
}
