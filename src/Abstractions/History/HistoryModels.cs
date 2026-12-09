// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.History;

/// <summary>
/// Represents the identity of an orchestration instance and optional execution generation.
/// </summary>
/// <param name="InstanceId">The unique instance ID of the orchestration.</param>
/// <param name="ExecutionId">The optional execution ID of a specific run of the orchestration.</param>
public sealed record OrchestrationInstance(string InstanceId, string? ExecutionId = null);

/// <summary>
/// Represents parent orchestration metadata recorded on a sub-orchestration's start event.
/// </summary>
/// <param name="TaskScheduledId">The scheduled event ID in the parent orchestration.</param>
/// <param name="Name">The name of the parent orchestration.</param>
/// <param name="Version">The optional version of the parent orchestration.</param>
/// <param name="OrchestrationInstance">The parent orchestration instance identity.</param>
public sealed record ParentInstanceInfo(
    int TaskScheduledId,
    string? Name,
    string? Version,
    OrchestrationInstance? OrchestrationInstance);

/// <summary>
/// Represents W3C distributed trace context metadata carried on history events and requests.
/// </summary>
/// <param name="TraceParent">The W3C traceparent header value.</param>
/// <param name="TraceState">The optional W3C tracestate header value.</param>
public sealed record TraceContext(string TraceParent, string? TraceState = null);

/// <summary>
/// Represents a snapshot of orchestration state carried inside a <see cref="HistoryStateEvent"/>.
/// </summary>
/// <param name="InstanceId">The orchestration instance ID.</param>
/// <param name="Name">The orchestration name.</param>
/// <param name="Version">The optional orchestration version.</param>
/// <param name="Status">The orchestration runtime status.</param>
/// <param name="CreatedTime">The UTC timestamp when the orchestration was created.</param>
/// <param name="LastUpdatedTime">The UTC timestamp when the orchestration was last updated.</param>
/// <param name="ScheduledStartTime">The optional scheduled start timestamp.</param>
/// <param name="Input">The optional serialized input.</param>
/// <param name="Output">The optional serialized output.</param>
/// <param name="CustomStatus">The optional serialized custom status.</param>
/// <param name="FailureDetails">The optional failure details.</param>
/// <param name="Tags">Optional tags associated with the orchestration.</param>
public sealed record HistoryOrchestrationState(
    string InstanceId,
    string Name,
    string? Version,
    OrchestrationRuntimeStatus Status,
    DateTimeOffset CreatedTime,
    DateTimeOffset LastUpdatedTime,
    DateTimeOffset? ScheduledStartTime = null,
    string? Input = null,
    string? Output = null,
    string? CustomStatus = null,
    TaskFailureDetails? FailureDetails = null,
    IReadOnlyDictionary<string, string>? Tags = null);
