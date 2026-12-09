// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Converters;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.DurableTask.Worker.Execution;

namespace Microsoft.DurableTask.Worker.Tests.Execution;

public class NativeExecutorTests
{
    static readonly DateTimeOffset BaseTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TaskOrchestrationExecutor_ActivityScheduleAndReplay_CompletesDeterministically()
    {
        // Arrange
        ITaskOrchestrator orchestrator = FuncTaskOrchestrator.Create<string, string>(async (ctx, input) =>
        {
            string greeting = await ctx.CallActivityAsync<string>("SayHello", input);
            return $"{greeting}!";
        });

        OrchestrationRuntimeState turn1State = new();
        turn1State.AddEvent(new OrchestratorStartedEvent(-1, BaseTime));
        turn1State.AddEvent(new ExecutionStartedEvent(
            -1,
            BaseTime,
            "HelloOrch",
            Input: JsonDataConverter.Default.Serialize("World"),
            OrchestrationInstance: new OrchestrationInstance("inst-1", "exec-1")));

        // Act - Turn 1
        TaskOrchestrationExecutor turn1 = new(turn1State, orchestrator);
        OrchestrationExecutionResult result1 = turn1.Execute();

        // Assert - Turn 1
        result1.IsCompleted.Should().BeFalse();
        ScheduleTaskAction scheduled = result1.Actions.Should().ContainSingle().Which.Should().BeOfType<ScheduleTaskAction>().Subject;
        scheduled.Id.Should().Be(0);
        scheduled.Name.Should().Be("SayHello");
        scheduled.Input.Should().Be("\"World\"");

        // Arrange - Turn 2 replay
        OrchestrationRuntimeState turn2State = new(
        [
            new OrchestratorStartedEvent(-1, BaseTime),
            new ExecutionStartedEvent(
                -1,
                BaseTime,
                "HelloOrch",
                Input: JsonDataConverter.Default.Serialize("World"),
                OrchestrationInstance: new OrchestrationInstance("inst-1", "exec-1")),
            new TaskScheduledEvent(0, BaseTime, "SayHello", Input: "\"World\""),
            new OrchestratorCompletedEvent(-1, BaseTime),
        ]);
        turn2State.AddEvent(new OrchestratorStartedEvent(-1, BaseTime.AddSeconds(1)));
        turn2State.AddEvent(new TaskCompletedEvent(-1, BaseTime.AddSeconds(1), 0, "\"Hello World\""));

        // Act - Turn 2
        TaskOrchestrationExecutor turn2 = new(turn2State, orchestrator);
        OrchestrationExecutionResult result2 = turn2.Execute();

        // Assert - Turn 2
        result2.IsCompleted.Should().BeTrue();
        CompleteOrchestrationAction completed = result2.Actions.Should().ContainSingle().Which.Should().BeOfType<CompleteOrchestrationAction>().Subject;
        completed.OrchestrationStatus.Should().Be(OrchestrationRuntimeStatus.Completed);
        completed.Result.Should().Be("\"Hello World!\"");
    }

    [Fact]
    public void TaskOrchestrationExecutor_NonDeterministicReplay_FailsWithNonRetriableDetails()
    {
        // Arrange
        ITaskOrchestrator orchestrator = FuncTaskOrchestrator.Create<object?, string>(async (ctx, _) =>
            await ctx.CallActivityAsync<string>("ActivityB"));

        OrchestrationRuntimeState state = new(
        [
            new OrchestratorStartedEvent(-1, BaseTime),
            new ExecutionStartedEvent(-1, BaseTime, "Orch", OrchestrationInstance: new OrchestrationInstance("inst-nd", "exec-1")),
            new TaskScheduledEvent(0, BaseTime, "ActivityA"),
            new OrchestratorCompletedEvent(-1, BaseTime),
        ]);
        state.AddEvent(new OrchestratorStartedEvent(-1, BaseTime.AddSeconds(1)));
        state.AddEvent(new TaskCompletedEvent(-1, BaseTime.AddSeconds(1), 0, "\"ok\""));

        // Act
        TaskOrchestrationExecutor executor = new(state, orchestrator);
        OrchestrationExecutionResult result = executor.Execute();

        // Assert
        CompleteOrchestrationAction failed = result.Actions.Should().ContainSingle().Which.Should().BeOfType<CompleteOrchestrationAction>().Subject;
        failed.OrchestrationStatus.Should().Be(OrchestrationRuntimeStatus.Failed);
        failed.FailureDetails.Should().NotBeNull();
        failed.FailureDetails!.IsCausedBy<NonDeterministicOrchestrationException>().Should().BeTrue();
        failed.FailureDetails.IsNonRetriable.Should().BeTrue();
    }

    [Fact]
    public void TaskOrchestrationExecutor_RetryPolicyWithHandleFailure_SchedulesTimerThenStopsOnFalse()
    {
        // Arrange
        RetryPolicy policy = new(3, TimeSpan.FromSeconds(5))
        {
            HandleFailure = details => details.IsCausedBy<InvalidOperationException>(),
        };
        ITaskOrchestrator orchestrator = FuncTaskOrchestrator.Create<object?, string>(async (ctx, _) =>
            await ctx.CallActivityAsync<string>("Flaky", options: TaskOptions.FromRetryPolicy(policy)));

        TaskFailureDetails retriableFailure = new(typeof(InvalidOperationException).FullName!, "transient", null, null, null);
        OrchestrationRuntimeState state = new(
        [
            new OrchestratorStartedEvent(-1, BaseTime),
            new ExecutionStartedEvent(-1, BaseTime, "RetryOrch", OrchestrationInstance: new OrchestrationInstance("inst-retry", "exec-1")),
            new TaskScheduledEvent(0, BaseTime, "Flaky"),
            new OrchestratorCompletedEvent(-1, BaseTime),
        ]);
        state.AddEvent(new OrchestratorStartedEvent(-1, BaseTime.AddSeconds(1)));
        state.AddEvent(new TaskFailedEvent(-1, BaseTime.AddSeconds(1), 0, retriableFailure));

        // Act
        OrchestrationExecutionResult result = new TaskOrchestrationExecutor(state, orchestrator).Execute();

        // Assert
        CreateTimerAction timer = result.Actions.Should().ContainSingle().Which.Should().BeOfType<CreateTimerAction>().Subject;
        timer.Id.Should().Be(1);
        timer.FireAt.Should().Be(BaseTime.AddSeconds(6));
    }

    [Fact]
    public void TaskOrchestrationExecutor_NativeEntityCriticalSection_EmitsSortedLockCallAndUnlock()
    {
        // Arrange
        EntityInstanceId eB = new("counter", "b");
        EntityInstanceId eA = new("counter", "a");
        ITaskOrchestrator orchestrator = FuncTaskOrchestrator.Create<object?, int>(async (ctx, _) =>
        {
            await using (await ctx.Entities.LockEntitiesAsync(eB, eA))
            {
                return await ctx.Entities.CallEntityAsync<int>(eA, "Get");
            }
        });

        OrchestrationRuntimeState turn1 = new();
        turn1.AddEvent(new OrchestratorStartedEvent(-1, BaseTime));
        turn1.AddEvent(new ExecutionStartedEvent(-1, BaseTime, "EntityOrch", OrchestrationInstance: new OrchestrationInstance("inst-ent", "exec-1")));

        // Act - Turn 1: emits sorted lock request
        TaskOrchestrationExecutor executor = new(turn1, orchestrator);
        OrchestrationExecutionResult res1 = executor.Execute();

        // Assert - Turn 1
        SendEntityLockRequestAction lockReq = res1.Actions.Should().ContainSingle().Which.Should().BeOfType<SendEntityLockRequestAction>().Subject;
        lockReq.LockSet.Should().ContainInOrder(eA, eB);

        // Act - Turn 2 (extended session): grant lock -> emits entity call
        OrchestrationExecutionResult res2 = executor.ExecuteNewEvents(
        [
            new OrchestratorStartedEvent(-1, BaseTime.AddSeconds(1)),
            new EntityLockGrantedEvent(-1, BaseTime.AddSeconds(1), lockReq.CriticalSectionId),
        ]);

        // Assert - Turn 2
        SendEntityOperationCallAction callAction = res2.Actions.Should().ContainSingle().Which.Should().BeOfType<SendEntityOperationCallAction>().Subject;
        callAction.TargetEntity.Should().Be(eA);
        callAction.Operation.Should().Be("Get");

        // Act - Turn 3 (extended session): complete call -> emits unlocks + completion
        OrchestrationExecutionResult res3 = executor.ExecuteNewEvents(
        [
            new OrchestratorStartedEvent(-1, BaseTime.AddSeconds(2)),
            new EntityOperationCompletedEvent(-1, BaseTime.AddSeconds(2), callAction.RequestId, "42"),
        ]);

        // Assert - Turn 3
        res3.IsCompleted.Should().BeTrue();
        res3.Actions.OfType<SendEntityUnlockAction>().Select(u => u.TargetEntity).Should().ContainInOrder(eA, eB);
        CompleteOrchestrationAction done = res3.Actions.OfType<CompleteOrchestrationAction>().Should().ContainSingle().Subject;
        done.OrchestrationStatus.Should().Be(OrchestrationRuntimeStatus.Completed);
        done.Result.Should().Be("42");
    }

    [Fact]
    public async Task TaskActivityExecutor_CapturesExceptionProperties()
    {
        // Arrange
        ITaskActivity activity = FuncTaskActivity.Create<string, string>((_, _) => throw new InvalidOperationException("boom"));
        Mock<IExceptionPropertiesProvider> propsProvider = new();
        propsProvider
            .Setup(p => p.GetExceptionProperties(It.IsAny<Exception>()))
            .Returns(new Dictionary<string, object?> { ["errorCode"] = "E42" });

        TaskActivityExecutor executor = new(exceptionPropertiesProvider: propsProvider.Object);
        ActivityExecutionRequest request = new(new OrchestrationInstance("inst-1"), "FailAct", Version: null, TaskId: 0);

        // Act
        ActivityExecutionResult result = await executor.ExecuteAsync(request, activity);

        // Assert
        result.Result.Should().BeNull();
        result.FailureDetails.Should().NotBeNull();
        result.FailureDetails!.ErrorMessage.Should().Be("boom");
        result.FailureDetails.Properties.Should().ContainKey("errorCode").WhoseValue.Should().Be("E42");
    }

    [Fact]
    public async Task TaskEntityExecutor_RollsBackStateAndActionsOnOperationFailure()
    {
        // Arrange
        TaskEntityExecutor executor = new();
        EntityInstanceId id = new("counter", "1");
        ITaskEntity entity = new FailingCounterEntity();
        EntityBatchRequest batch = new(
            id,
            EntityState: "10",
            Operations:
            [
                new EntityOperationRequest("Add", "req-1", "5"),
                new EntityOperationRequest("FailAfterMutation", "req-2", null),
            ]);

        // Act
        EntityBatchResult result = await executor.ExecuteBatchAsync(batch, entity);

        // Assert
        result.EntityState.Should().Be("15");
        result.Results.Should().HaveCount(2);
        result.Results[0].IsError.Should().BeFalse();
        result.Results[1].IsError.Should().BeTrue();
        result.Actions.Should().ContainSingle().Which.Should().BeOfType<SendSignalEntityAction>();
    }

    sealed class FailingCounterEntity : ITaskEntity
    {
        public ValueTask<object?> RunAsync(TaskEntityOperation operation)
        {
            int value = operation.State.GetState<int>();
            if (operation.Name == "Add")
            {
                value += operation.GetInput<int>();
                operation.State.SetState(value);
                operation.Context.SignalEntity(new EntityInstanceId("audit", "1"), "Log", value);
                return new ValueTask<object?>(value);
            }

            operation.State.SetState(999);
            operation.Context.SignalEntity(new EntityInstanceId("audit", "1"), "ShouldRollback", 999);
            throw new InvalidOperationException("rolled back");
        }
    }
}
