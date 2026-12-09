// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Testing;
using Xunit;

namespace InProcessTestHost.Tests;

public class InProcessEntityAndHistoryTests
{
    [Fact]
    public async Task InProcessRuntime_ExecutesSubOrchestrationRetriesAndReturnsNativeHistory()
    {
        // Arrange
        int attempts = 0;
        await using DurableTaskTestHost host = await DurableTaskTestHost.StartAsync(tasks =>
        {
            tasks.AddOrchestratorFunc("Parent", async ctx =>
            {
                string child = await ctx.CallSubOrchestratorAsync<string>("Child", "hello");
                return $"parent:{child}";
            });
            tasks.AddOrchestratorFunc<string, string>("Child", async (ctx, input) =>
            {
                RetryPolicy policy = new(3, TimeSpan.FromMilliseconds(10));
                return await ctx.CallActivityAsync<string>("FlakyEcho", input, TaskOptions.FromRetryPolicy(policy));
            });
            tasks.AddActivityFunc<string, string>("FlakyEcho", (_, input) =>
            {
                if (Interlocked.Increment(ref attempts) < 2)
                {
                    throw new InvalidOperationException("transient");
                }

                return input.ToUpperInvariant();
            });
        });

        // Act
        string instanceId = await host.Client.ScheduleNewOrchestrationInstanceAsync("Parent");
        OrchestrationMetadata metadata = await host.Client.WaitForInstanceCompletionAsync(
            instanceId,
            getInputsAndOutputs: true);
        IReadOnlyList<HistoryEvent> history = await host.Client.GetOrchestrationHistoryAsync(instanceId);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, metadata.RuntimeStatus);
        Assert.Equal("parent:HELLO", metadata.ReadOutputAs<string>());
        Assert.Equal(2, attempts);
        Assert.Contains(history, e => e is ExecutionStartedEvent started && started.Name == "Parent");
        Assert.Contains(history, e => e is SubOrchestrationInstanceCreatedEvent created && created.Name == "Child");
        Assert.Contains(history, e => e is SubOrchestrationInstanceCompletedEvent);
        Assert.Contains(history, e => e is ExecutionCompletedEvent completed && completed.OrchestrationStatus == OrchestrationRuntimeStatus.Completed);
    }

    [Fact]
    public async Task InProcessRuntime_ExecutesEntitiesAndCriticalSectionLocksWithoutGrpc()
    {
        // Arrange
        await using DurableTaskTestHost host = await DurableTaskTestHost.StartAsync(tasks =>
        {
            tasks.AddEntity<CounterEntity>("Counter");
            tasks.AddOrchestratorFunc("Transfer", async ctx =>
            {
                EntityInstanceId src = new("Counter", "a");
                EntityInstanceId dst = new("Counter", "b");

                await using (await ctx.Entities.LockEntitiesAsync(dst, src))
                {
                    int a = await ctx.Entities.CallEntityAsync<int>(src, "Add", 10);
                    int b = await ctx.Entities.CallEntityAsync<int>(dst, "Add", a);
                    return b;
                }
            });
        });

        // Act
        string instanceId = await host.Client.ScheduleNewOrchestrationInstanceAsync("Transfer");
        OrchestrationMetadata metadata = await host.Client.WaitForInstanceCompletionAsync(
            instanceId,
            getInputsAndOutputs: true);
        IReadOnlyList<HistoryEvent> history = await host.Client.GetOrchestrationHistoryAsync(instanceId);
        EntityMetadata<int>? entityB = await host.Client.Entities.GetEntityAsync<int>(new EntityInstanceId("Counter", "b"), includeState: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, metadata.RuntimeStatus);
        Assert.Equal(10, metadata.ReadOutputAs<int>());
        Assert.NotNull(entityB);
        Assert.Equal(10, entityB!.State);
        Assert.Null(entityB.LockedBy);
        Assert.Contains(history, e => e is EntityLockRequestedEvent);
        Assert.Contains(history, e => e is EntityLockGrantedEvent);
        Assert.Contains(history, e => e is EntityOperationCalledEvent);
        Assert.Contains(history, e => e is EntityUnlockSentEvent);
    }

    sealed class CounterEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }
    }
}
