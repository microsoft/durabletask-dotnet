// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Deterministic single-threaded <see cref="TaskScheduler"/> used to execute orchestrator continuations
/// synchronously on the replay thread.
/// </summary>
sealed class SynchronousTaskScheduler : TaskScheduler
{
    public override int MaximumConcurrencyLevel => 1;

    protected override void QueueTask(Task task)
    {
        this.TryExecuteTask(task);
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
    {
        return this.TryExecuteTask(task);
    }

    protected override IEnumerable<Task> GetScheduledTasks()
    {
        return Array.Empty<Task>();
    }
}

/// <summary>
/// <see cref="SynchronizationContext"/> that dispatches orchestrator continuations onto the deterministic
/// <see cref="SynchronousTaskScheduler"/>.
/// </summary>
sealed class TaskOrchestrationSynchronizationContext : SynchronizationContext
{
    readonly TaskScheduler scheduler;

    public TaskOrchestrationSynchronizationContext(TaskScheduler scheduler)
    {
        this.scheduler = scheduler;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        Task.Factory.StartNew(
            () => d(state),
            CancellationToken.None,
            TaskCreationOptions.None,
            this.scheduler);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        Task t = new(() => d(state));
        t.RunSynchronously(this.scheduler);
        t.GetAwaiter().GetResult();
    }
}
