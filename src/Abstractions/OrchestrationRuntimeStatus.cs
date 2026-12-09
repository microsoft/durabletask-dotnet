// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask;

/// <summary>
/// Enum describing the runtime status of an orchestration.
/// </summary>
public enum OrchestrationRuntimeStatus
{
    /// <summary>
    /// The orchestration started running.
    /// </summary>
    Running = 0,

    /// <summary>
    /// The orchestration completed normally.
    /// </summary>
    Completed = 1,

    /// <summary>
    /// The orchestration is transitioning into a new instance.
    /// </summary>
    [Obsolete("The ContinuedAsNew status is obsolete and exists only for compatibility reasons.")]
    ContinuedAsNew = 2,

    /// <summary>
    /// The orchestration completed with an unhandled exception.
    /// </summary>
    Failed = 3,

    /// <summary>
    /// The orchestration was abruptly terminated via a management API call.
    /// </summary>
    Terminated = 5,

    /// <summary>
    /// The orchestration was scheduled but hasn't started running.
    /// </summary>
    Pending = 6,

    /// <summary>
    /// The orchestration has been suspended.
    /// </summary>
    Suspended = 7,
}
