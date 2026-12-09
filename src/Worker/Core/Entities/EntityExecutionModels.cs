// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;

namespace Microsoft.DurableTask.Worker.Entities;

/// <summary>
/// Represents a single operation to execute against a durable entity.
/// </summary>
/// <param name="Operation">The operation name.</param>
/// <param name="RequestId">The unique request ID.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="ParentTraceContext">Optional distributed trace context from the caller.</param>
public sealed record EntityOperationRequest(
    string Operation,
    string RequestId,
    string? Input = null,
    TraceContext? ParentTraceContext = null);

/// <summary>
/// Represents a batch of operations to execute sequentially against a durable entity.
/// </summary>
/// <param name="InstanceId">The target entity instance ID.</param>
/// <param name="EntityState">The current serialized entity state, or <c>null</c> if the entity does not exist yet.</param>
/// <param name="Operations">The ordered operations to execute.</param>
public sealed record EntityBatchRequest(
    EntityInstanceId InstanceId,
    string? EntityState,
    IReadOnlyList<EntityOperationRequest> Operations);

/// <summary>
/// Represents the outcome of executing a single entity operation.
/// </summary>
/// <param name="Result">The optional serialized return value.</param>
/// <param name="FailureDetails">Optional failure details if the operation threw an unhandled exception.</param>
/// <param name="StartTimeUtc">The UTC timestamp when execution started.</param>
/// <param name="EndTimeUtc">The UTC timestamp when execution ended.</param>
public sealed record EntityOperationResult(
    string? Result = null,
    TaskFailureDetails? FailureDetails = null,
    DateTimeOffset StartTimeUtc = default,
    DateTimeOffset EndTimeUtc = default)
{
    /// <summary>
    /// Gets a value indicating whether the operation failed.
    /// </summary>
    public bool IsError => this.FailureDetails is not null;
}

/// <summary>
/// Base immutable record for side-effect actions emitted by an entity operation.
/// </summary>
public abstract record EntityOperationAction;

/// <summary>
/// Entity action requesting a one-way signal to another entity.
/// </summary>
/// <param name="InstanceId">The target entity instance ID string.</param>
/// <param name="Name">The target operation name.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="ScheduledTime">Optional scheduled UTC delivery time.</param>
/// <param name="RequestTime">Optional UTC request creation time.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
public sealed record SendSignalEntityAction(
    string InstanceId,
    string Name,
    string? Input = null,
    DateTimeOffset? ScheduledTime = null,
    DateTimeOffset? RequestTime = null,
    TraceContext? ParentTraceContext = null) : EntityOperationAction;

/// <summary>
/// Entity action requesting the creation of a new orchestration instance.
/// </summary>
/// <param name="InstanceId">The orchestration instance ID.</param>
/// <param name="Name">The orchestrator name.</param>
/// <param name="Version">Optional orchestrator version.</param>
/// <param name="Input">Optional serialized input.</param>
/// <param name="Tags">Optional metadata tags.</param>
/// <param name="ScheduledStartTime">Optional scheduled start time.</param>
/// <param name="RequestTime">Optional UTC request creation time.</param>
/// <param name="ParentTraceContext">Optional distributed trace context.</param>
public sealed record StartNewOrchestrationEntityAction(
    string InstanceId,
    string Name,
    string? Version = null,
    string? Input = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    DateTimeOffset? ScheduledStartTime = null,
    DateTimeOffset? RequestTime = null,
    TraceContext? ParentTraceContext = null) : EntityOperationAction;

/// <summary>
/// Represents the result of executing a batch of entity operations.
/// </summary>
/// <param name="EntityState">The resulting serialized entity state, or <c>null</c> if deleted.</param>
/// <param name="Results">The per-operation results in execution order.</param>
/// <param name="Actions">The committed outgoing actions emitted by successful operations.</param>
/// <param name="FailureDetails">Optional framework-level failure details if the batch itself could not be executed.</param>
public sealed record EntityBatchResult(
    string? EntityState,
    IReadOnlyList<EntityOperationResult> Results,
    IReadOnlyList<EntityOperationAction> Actions,
    TaskFailureDetails? FailureDetails = null);
