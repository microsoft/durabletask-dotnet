// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.History;

/// <summary>
/// Recorded when an orchestration signals an entity operation (one-way).
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="RequestId">The unique request ID for the signal.</param>
/// <param name="Operation">The entity operation name.</param>
/// <param name="ScheduledTime">Optional scheduled delivery time.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="TargetInstanceId">Optional target entity instance ID.</param>
public sealed record EntityOperationSignaledEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string RequestId,
    string Operation,
    DateTimeOffset? ScheduledTime = null,
    string? Input = null,
    string? TargetInstanceId = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EntityOperationSignaled;
}

/// <summary>
/// Recorded when an orchestration calls an entity operation (two-way).
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="RequestId">The unique request ID for the call.</param>
/// <param name="Operation">The entity operation name.</param>
/// <param name="ScheduledTime">Optional scheduled delivery time.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="ParentInstanceId">Optional calling orchestration instance ID.</param>
/// <param name="ParentExecutionId">Optional calling orchestration execution ID.</param>
/// <param name="TargetInstanceId">Optional target entity instance ID.</param>
public sealed record EntityOperationCalledEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string RequestId,
    string Operation,
    DateTimeOffset? ScheduledTime = null,
    string? Input = null,
    string? ParentInstanceId = null,
    string? ParentExecutionId = null,
    string? TargetInstanceId = null) : HistoryEvent(EventId, Timestamp)
{
    /// <summary>
    /// Gets the optional critical section identifier if this call was issued while holding an entity lock.
    /// </summary>
    public string? CriticalSectionId { get; init; }

    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EntityOperationCalled;
}

/// <summary>
/// Recorded when an entity operation call completes successfully.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="RequestId">The request ID matching the call.</param>
/// <param name="Output">Optional serialized operation output.</param>
public sealed record EntityOperationCompletedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string RequestId,
    string? Output = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EntityOperationCompleted;
}

/// <summary>
/// Recorded when an entity operation call fails.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="RequestId">The request ID matching the call.</param>
/// <param name="FailureDetails">Optional structured failure details.</param>
public sealed record EntityOperationFailedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string RequestId,
    TaskFailureDetails? FailureDetails = null) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EntityOperationFailed;
}

/// <summary>
/// Recorded when an orchestration requests locks on a set of entities for a critical section.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="CriticalSectionId">The critical section identifier.</param>
/// <param name="LockSet">The ordered set of entity instance IDs to lock.</param>
/// <param name="Position">The current index in <paramref name="LockSet"/>.</param>
/// <param name="ParentInstanceId">Optional calling orchestration instance ID.</param>
public sealed record EntityLockRequestedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string CriticalSectionId,
    IReadOnlyList<string> LockSet,
    int Position = 0,
    string? ParentInstanceId = null) : HistoryEvent(EventId, Timestamp)
{
    /// <summary>
    /// Gets the optional calling orchestration execution ID.
    /// </summary>
    public string? ParentExecutionId { get; init; }

    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EntityLockRequested;
}

/// <summary>
/// Recorded when all requested locks for a critical section are granted to the orchestration.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="CriticalSectionId">The critical section identifier.</param>
public sealed record EntityLockGrantedEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string CriticalSectionId) : HistoryEvent(EventId, Timestamp)
{
    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EntityLockGranted;
}

/// <summary>
/// Recorded when an orchestration sends an unlock message for a locked entity.
/// </summary>
/// <param name="EventId">The event ID.</param>
/// <param name="Timestamp">The event UTC timestamp.</param>
/// <param name="CriticalSectionId">The critical section identifier.</param>
/// <param name="ParentInstanceId">Optional calling orchestration instance ID.</param>
/// <param name="TargetInstanceId">Optional target entity instance ID.</param>
public sealed record EntityUnlockSentEvent(
    int EventId,
    DateTimeOffset Timestamp,
    string CriticalSectionId,
    string? ParentInstanceId = null,
    string? TargetInstanceId = null) : HistoryEvent(EventId, Timestamp)
{
    /// <summary>
    /// Gets the optional calling orchestration execution ID.
    /// </summary>
    public string? ParentExecutionId { get; init; }

    /// <inheritdoc/>
    public override HistoryEventType EventType => HistoryEventType.EntityUnlockSent;
}
