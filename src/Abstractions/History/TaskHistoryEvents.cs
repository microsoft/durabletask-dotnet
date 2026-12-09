// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.History;

/// <summary>
/// Recorded when an activity task is scheduled by an orchestration.
/// </summary>
/// <param name="EventId">The event ID matching the scheduled task ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="Name">The activity name.</param>
/// <param name="Version">The optional activity version.</param>
/// <param name="Input">The optional serialized activity input.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
/// <param name="Tags">Optional metadata tags.</param>
public sealed record TaskScheduledEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string Name,
    string? Version = null,
    string? Input = null,
    TraceContext? ParentTraceContext = null,
    IReadOnlyDictionary<string, string>? Tags = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.TaskScheduled;
}

/// <summary>
/// Recorded when a scheduled activity task completes successfully.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="TaskScheduledId">The event ID of the matching <see cref="TaskScheduledEvent"/>.</param>
/// <param name="Result">The optional serialized result.</param>
public sealed record TaskCompletedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    int TaskScheduledId,
    string? Result = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.TaskCompleted;
}

/// <summary>
/// Recorded when a scheduled activity task fails with an unhandled exception.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="TaskScheduledId">The event ID of the matching <see cref="TaskScheduledEvent"/>.</param>
/// <param name="FailureDetails">Optional structured failure details.</param>
public sealed record TaskFailedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    int TaskScheduledId,
    TaskFailureDetails? FailureDetails = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.TaskFailed;
}

/// <summary>
/// Recorded when a sub-orchestration instance is created.
/// </summary>
/// <param name="EventId">The event ID matching the scheduled task ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="InstanceId">The sub-orchestration instance ID.</param>
/// <param name="Name">The sub-orchestration name.</param>
/// <param name="Version">The optional sub-orchestration version.</param>
/// <param name="Input">The optional serialized input.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
/// <param name="Tags">Optional metadata tags.</param>
public sealed record SubOrchestrationInstanceCreatedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string InstanceId,
    string Name,
    string? Version = null,
    string? Input = null,
    TraceContext? ParentTraceContext = null,
    IReadOnlyDictionary<string, string>? Tags = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.SubOrchestrationInstanceCreated;
}

/// <summary>
/// Recorded when a sub-orchestration instance completes successfully.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="TaskScheduledId">The event ID of the matching <see cref="SubOrchestrationInstanceCreatedEvent"/>.</param>
/// <param name="Result">The optional serialized output.</param>
public sealed record SubOrchestrationInstanceCompletedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    int TaskScheduledId,
    string? Result = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.SubOrchestrationInstanceCompleted;
}

/// <summary>
/// Recorded when a sub-orchestration instance fails.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="TaskScheduledId">The event ID of the matching <see cref="SubOrchestrationInstanceCreatedEvent"/>.</param>
/// <param name="FailureDetails">Optional structured failure details.</param>
public sealed record SubOrchestrationInstanceFailedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    int TaskScheduledId,
    TaskFailureDetails? FailureDetails = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.SubOrchestrationInstanceFailed;
}

/// <summary>
/// Recorded when a durable timer is created.
/// </summary>
/// <param name="EventId">The event ID matching the timer ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="FireAt">The UTC timestamp when the timer is scheduled to fire.</param>
public sealed record TimerCreatedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    DateTimeOffset FireAt) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.TimerCreated;
}

/// <summary>
/// Recorded when a durable timer fires.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="FireAt">The UTC timestamp at which the timer was scheduled to fire.</param>
/// <param name="TimerId">The event ID of the matching <see cref="TimerCreatedEvent"/>.</param>
public sealed record TimerFiredEvent(
    int EventId,
    DateTimeOffset Timestamp,
    DateTimeOffset FireAt,
    int TimerId) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.TimerFired;
}
