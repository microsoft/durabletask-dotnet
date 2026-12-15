// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;

namespace Microsoft.DurableTask.Worker.Actions;

/// <summary>
/// Identifies the kind of an <see cref="OrchestratorAction"/> emitted by an orchestration turn.
/// </summary>
public enum OrchestratorActionType
{
    /// <summary>
    /// Schedule an activity task.
    /// </summary>
    ScheduleTask,

    /// <summary>
    /// Create a sub-orchestration instance.
    /// </summary>
    CreateSubOrchestration,

    /// <summary>
    /// Create a durable timer.
    /// </summary>
    CreateTimer,

    /// <summary>
    /// Send an event to another orchestration instance.
    /// </summary>
    SendEvent,

    /// <summary>
    /// Complete, fail, terminate, or continue-as-new the current orchestration.
    /// </summary>
    CompleteOrchestration,

    /// <summary>
    /// Terminate another orchestration instance.
    /// </summary>
    TerminateOrchestration,

    /// <summary>
    /// Send a one-way signal to an entity.
    /// </summary>
    SendEntityOperationSignal,

    /// <summary>
    /// Send a two-way call to an entity.
    /// </summary>
    SendEntityOperationCall,

    /// <summary>
    /// Request locks on a set of entities for a critical section.
    /// </summary>
    SendEntityLockRequest,

    /// <summary>
    /// Release a lock on an entity.
    /// </summary>
    SendEntityUnlock,

    /// <summary>
    /// Rewind a failed orchestration with replacement history.
    /// </summary>
    RewindOrchestration,
}

/// <summary>
/// Base immutable record for all actions emitted by an orchestrator execution turn.
/// </summary>
/// <param name="Id">The deterministic sequence ID assigned to this action.</param>
public abstract record OrchestratorAction(int Id)
{
    /// <summary>
    /// Gets the action type discriminator.
    /// </summary>
    public abstract OrchestratorActionType ActionType { get; }
}

/// <summary>
/// Action requesting that the runtime schedule an activity task.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="Name">The activity name.</param>
/// <param name="Version">The optional activity version.</param>
/// <param name="Input">The optional serialized activity input.</param>
/// <param name="Tags">Optional metadata tags.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
public sealed record ScheduleTaskAction(
    int Id,
    string Name,
    string? Version = null,
    string? Input = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    TraceContext? ParentTraceContext = null) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.ScheduleTask;
}

/// <summary>
/// Action requesting that the runtime create a sub-orchestration instance.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="InstanceId">The target sub-orchestration instance ID.</param>
/// <param name="Name">The sub-orchestration name.</param>
/// <param name="Version">The optional sub-orchestration version.</param>
/// <param name="Input">The optional serialized input.</param>
/// <param name="Tags">Optional metadata tags.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
public sealed record CreateSubOrchestrationAction(
    int Id,
    string InstanceId,
    string Name,
    string? Version = null,
    string? Input = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    TraceContext? ParentTraceContext = null) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.CreateSubOrchestration;
}

/// <summary>
/// Action requesting that the runtime schedule a durable timer.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="FireAt">The UTC timestamp when the timer should fire.</param>
public sealed record CreateTimerAction(
    int Id,
    DateTimeOffset FireAt) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.CreateTimer;
}

/// <summary>
/// Action requesting that the runtime send an event to another orchestration instance.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="Instance">The target orchestration instance.</param>
/// <param name="EventName">The event name.</param>
/// <param name="EventData">The optional serialized event payload.</param>
public sealed record SendEventAction(
    int Id,
    OrchestrationInstance Instance,
    string EventName,
    string? EventData = null) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.SendEvent;
}

/// <summary>
/// Action completing the current orchestration execution.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="OrchestrationStatus">The resulting orchestration runtime status.</param>
/// <param name="Result">Optional serialized output or termination reason.</param>
/// <param name="FailureDetails">Optional structured failure details when <paramref name="OrchestrationStatus"/> is <see cref="OrchestrationRuntimeStatus.Failed"/>.</param>
/// <param name="NewVersion">Optional new version when continuing as new.</param>
/// <param name="CarryoverEvents">Optional carryover events when continuing as new.</param>
/// <param name="Tags">Optional metadata tags.</param>
public sealed record CompleteOrchestrationAction(
    int Id,
    OrchestrationRuntimeStatus OrchestrationStatus,
    string? Result = null,
    TaskFailureDetails? FailureDetails = null,
    string? NewVersion = null,
    IReadOnlyList<HistoryEvent>? CarryoverEvents = null,
    IReadOnlyDictionary<string, string>? Tags = null) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.CompleteOrchestration;
}

/// <summary>
/// Action requesting termination of another orchestration instance.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="InstanceId">The target instance ID.</param>
/// <param name="Reason">Optional termination reason.</param>
/// <param name="Recurse">A value indicating whether child sub-orchestrations should also be terminated.</param>
public sealed record TerminateOrchestrationAction(
    int Id,
    string InstanceId,
    string? Reason = null,
    bool Recurse = false) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.TerminateOrchestration;
}

/// <summary>
/// Action sending a one-way operation signal to a durable entity.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="TargetEntity">The target entity instance ID.</param>
/// <param name="Operation">The entity operation name.</param>
/// <param name="RequestId">The unique deterministic request ID.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="ScheduledTime">Optional scheduled UTC delivery time.</param>
public sealed record SendEntityOperationSignalAction(
    int Id,
    EntityInstanceId TargetEntity,
    string Operation,
    string RequestId,
    string? Input = null,
    DateTimeOffset? ScheduledTime = null) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.SendEntityOperationSignal;
}

/// <summary>
/// Action sending a two-way operation call to a durable entity.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="TargetEntity">The target entity instance ID.</param>
/// <param name="Operation">The entity operation name.</param>
/// <param name="RequestId">The unique deterministic request ID.</param>
/// <param name="ParentInstanceId">The calling orchestration instance ID.</param>
/// <param name="ParentExecutionId">The optional calling orchestration execution ID.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="ScheduledTime">Optional scheduled UTC delivery time.</param>
public sealed record SendEntityOperationCallAction(
    int Id,
    EntityInstanceId TargetEntity,
    string Operation,
    string RequestId,
    string ParentInstanceId,
    string? ParentExecutionId = null,
    string? Input = null,
    DateTimeOffset? ScheduledTime = null) : OrchestratorAction(Id)
{
    /// <summary>
    /// Gets the optional critical section identifier if this call was issued while holding an entity lock.
    /// </summary>
    public string? CriticalSectionId { get; init; }

    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.SendEntityOperationCall;
}

/// <summary>
/// Action requesting locks on a sorted set of entities to enter a critical section.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="CriticalSectionId">The deterministic critical section identifier.</param>
/// <param name="LockSet">The ordered list of entities to lock.</param>
/// <param name="Position">The current position in <paramref name="LockSet"/>.</param>
/// <param name="ParentInstanceId">The calling orchestration instance ID.</param>
public sealed record SendEntityLockRequestAction(
    int Id,
    string CriticalSectionId,
    IReadOnlyList<EntityInstanceId> LockSet,
    int Position,
    string ParentInstanceId) : OrchestratorAction(Id)
{
    /// <summary>
    /// Gets the optional calling orchestration execution ID.
    /// </summary>
    public string? ParentExecutionId { get; init; }

    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.SendEntityLockRequest;
}

/// <summary>
/// Action releasing a lock held on a durable entity.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="CriticalSectionId">The critical section identifier.</param>
/// <param name="TargetEntity">The entity to unlock.</param>
/// <param name="ParentInstanceId">The calling orchestration instance ID.</param>
public sealed record SendEntityUnlockAction(
    int Id,
    string CriticalSectionId,
    EntityInstanceId TargetEntity,
    string ParentInstanceId) : OrchestratorAction(Id)
{
    /// <summary>
    /// Gets the optional calling orchestration execution ID.
    /// </summary>
    public string? ParentExecutionId { get; init; }

    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.SendEntityUnlock;
}

/// <summary>
/// Action replacing an orchestration's history during a rewind operation.
/// </summary>
/// <param name="Id">The sequence ID of the action.</param>
/// <param name="NewHistory">The rewritten history events.</param>
public sealed record RewindOrchestrationAction(
    int Id,
    IReadOnlyList<HistoryEvent> NewHistory) : OrchestratorAction(Id)
{
    /// <inheritdoc/>
    public override OrchestratorActionType ActionType => OrchestratorActionType.RewindOrchestration;
}
