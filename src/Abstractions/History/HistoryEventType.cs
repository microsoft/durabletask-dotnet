// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.History;

/// <summary>
/// Identifies the kind of an orchestration <see cref="HistoryEvent"/>.
/// </summary>
public enum HistoryEventType
{
    /// <summary>
    /// The orchestration execution started.
    /// </summary>
    ExecutionStarted,

    /// <summary>
    /// The orchestration execution completed.
    /// </summary>
    ExecutionCompleted,

    /// <summary>
    /// The orchestration execution was terminated.
    /// </summary>
    ExecutionTerminated,

    /// <summary>
    /// The orchestration execution was suspended.
    /// </summary>
    ExecutionSuspended,

    /// <summary>
    /// The orchestration execution was resumed.
    /// </summary>
    ExecutionResumed,

    /// <summary>
    /// The orchestration execution was rewound.
    /// </summary>
    ExecutionRewound,

    /// <summary>
    /// An activity task was scheduled.
    /// </summary>
    TaskScheduled,

    /// <summary>
    /// An activity task completed.
    /// </summary>
    TaskCompleted,

    /// <summary>
    /// An activity task failed.
    /// </summary>
    TaskFailed,

    /// <summary>
    /// A sub-orchestration instance was created.
    /// </summary>
    SubOrchestrationInstanceCreated,

    /// <summary>
    /// A sub-orchestration instance completed.
    /// </summary>
    SubOrchestrationInstanceCompleted,

    /// <summary>
    /// A sub-orchestration instance failed.
    /// </summary>
    SubOrchestrationInstanceFailed,

    /// <summary>
    /// A durable timer was created.
    /// </summary>
    TimerCreated,

    /// <summary>
    /// A durable timer fired.
    /// </summary>
    TimerFired,

    /// <summary>
    /// An orchestrator turn started.
    /// </summary>
    OrchestratorStarted,

    /// <summary>
    /// An orchestrator turn completed.
    /// </summary>
    OrchestratorCompleted,

    /// <summary>
    /// An event was sent to another instance.
    /// </summary>
    EventSent,

    /// <summary>
    /// An external event was raised to this instance.
    /// </summary>
    EventRaised,

    /// <summary>
    /// A generic event was recorded.
    /// </summary>
    GenericEvent,

    /// <summary>
    /// A history state snapshot event was recorded.
    /// </summary>
    HistoryState,

    /// <summary>
    /// The orchestration continued as new.
    /// </summary>
    ContinueAsNew,

    /// <summary>
    /// A one-way signal was sent to an entity.
    /// </summary>
    EntityOperationSignaled,

    /// <summary>
    /// A two-way call was sent to an entity.
    /// </summary>
    EntityOperationCalled,

    /// <summary>
    /// An entity operation completed successfully.
    /// </summary>
    EntityOperationCompleted,

    /// <summary>
    /// An entity operation failed.
    /// </summary>
    EntityOperationFailed,

    /// <summary>
    /// A lock request was sent for a critical section over entities.
    /// </summary>
    EntityLockRequested,

    /// <summary>
    /// Locks were granted for a critical section over entities.
    /// </summary>
    EntityLockGranted,

    /// <summary>
    /// An unlock message was sent for a locked entity.
    /// </summary>
    EntityUnlockSent,
}
