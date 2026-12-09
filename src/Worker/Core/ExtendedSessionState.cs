// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Worker.Execution;

namespace Microsoft.DurableTask.Worker;

/// <summary>
/// Represents the cached state of an extended session for an orchestration.
/// </summary>
public sealed class ExtendedSessionState
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ExtendedSessionState"/> class.
    /// </summary>
    /// <param name="runtimeState">The orchestration's runtime state.</param>
    /// <param name="orchestrationExecutor">The <see cref="TaskOrchestrationExecutor"/> for the orchestration.</param>
    public ExtendedSessionState(OrchestrationRuntimeState runtimeState, TaskOrchestrationExecutor orchestrationExecutor)
    {
        this.RuntimeState = Check.NotNull(runtimeState);
        this.OrchestrationExecutor = Check.NotNull(orchestrationExecutor);
    }

    /// <summary>
    /// Gets the saved runtime state of the orchestration.
    /// </summary>
    public OrchestrationRuntimeState RuntimeState { get; }

    /// <summary>
    /// Gets the saved <see cref="TaskOrchestrationExecutor"/>.
    /// </summary>
    public TaskOrchestrationExecutor OrchestrationExecutor { get; }
}
