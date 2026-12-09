// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Grpc.Core;
using Microsoft.DurableTask.AzureBlobPayloads;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Converters;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.LargePayloadPurge.Abstractions;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.DurableTask.Extensions.AzureBlobPayloads.Tests.AutoPurge;

public class AlternateHostPurgeTaskTests
{
    [Fact]
    public async Task ActualTasks_ExecuteWithNativeExecutors_AndPreserveCorrelationAcrossReplayAsync()
    {
        // Arrange
        const string FirstToken = "opaque:row/one+==";
        const string SecondToken = "opaque:\"row two\"";
        List<LargePayloadTombstone> tombstones =
        [
            new(FirstToken, "blob:v2:https://account.blob.core.windows.net/payloads/one"),
            new(SecondToken, "blob:v2:https://account.blob.core.windows.net/payloads/two"),
        ];
        Mock<ILargePayloadPurgeClient> purge = new(MockBehavior.Strict);
        DateTime? fetchDeadline = null;
        DateTime? reportDeadline = null;
        purge.Setup(p => p.GetLargePayloadTombstonesAsync(37, It.IsAny<DateTime>(), default))
            .Callback<int, DateTime, CancellationToken>((_, deadline, _) => fetchDeadline = deadline)
            .ReturnsAsync(tombstones);
        List<LargePayloadPurgeResult>? reported = null;
        purge.Setup(p => p.ReportLargePayloadPurgeResultsAsync(It.IsAny<IReadOnlyList<LargePayloadPurgeResult>>(), It.IsAny<DateTime>(), default))
            .Callback<IReadOnlyList<LargePayloadPurgeResult>, DateTime, CancellationToken>((results, deadline, _) =>
            {
                reported = results.ToList();
                reportDeadline = deadline;
            }).Returns(Task.CompletedTask);
        Mock<PayloadStore> store = new(MockBehavior.Strict);
        store.Setup(s => s.DeleteAsync(tombstones[0].PayloadToken, It.IsAny<CancellationToken>())).ReturnsAsync(PayloadDeleteOutcome.Deleted);
        store.Setup(s => s.DeleteAsync(tombstones[1].PayloadToken, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        Driver driver = new(new(37));
        DateTime earliestDeadline = DateTime.UtcNow.AddSeconds(60);

        // Act
        ScheduleTaskAction fetch = driver.SingleActivity(nameof(GetLargePayloadTombstonesActivity));
        Assert.Equal("37", fetch.Input);
        await driver.RunActivityAsync(fetch, new GetLargePayloadTombstonesActivity(purge.Object, NullLogger<GetLargePayloadTombstonesActivity>.Instance));
        ScheduleTaskAction delete = driver.SingleActivity(nameof(DeleteExternalBlobActivity));
        Assert.StartsWith("[", delete.Input);
        await driver.RunActivityAsync(delete, new DeleteExternalBlobActivity(store.Object, NullLogger<DeleteExternalBlobActivity>.Instance));
        ScheduleTaskAction report = driver.SingleActivity(nameof(ReportLargePayloadPurgeResultsActivity));
        Assert.StartsWith("[", report.Input);
        await driver.RunActivityAsync(report, new ReportLargePayloadPurgeResultsActivity(purge.Object, NullLogger<ReportLargePayloadPurgeResultsActivity>.Instance));

        // Assert
        Assert.Equal(new[]
        {
            new LargePayloadPurgeResult(FirstToken, LargePayloadPurgeDisposition.Deleted),
            new LargePayloadPurgeResult(SecondToken, LargePayloadPurgeDisposition.Retry),
        }, reported);
        Assert.Contains("\"PurgedCount\":1", driver.Result.CustomStatus);
        Assert.Equal("37", driver.SingleActivity(nameof(GetLargePayloadTombstonesActivity)).Input);
        Assert.All(new[] { fetchDeadline, reportDeadline }, deadline =>
        {
            DateTime actualDeadline = Assert.IsType<DateTime>(deadline);
            Assert.Equal(DateTimeKind.Utc, actualDeadline.Kind);
            Assert.InRange(actualDeadline, earliestDeadline, DateTime.UtcNow.AddSeconds(60));
        });
        Assert.Equal(driver.Snapshot(), driver.ReplaySnapshot());
        store.VerifyAll();
        purge.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedActivity_FailureDetailsReachOrchestrator_AndEventResumesWithoutRetryAsync(bool reportFailure)
    {
        // Arrange
        Mock<ILargePayloadPurgeClient> purge = new(MockBehavior.Strict);
        RpcException unsupported = new(new Status(StatusCode.Unimplemented, "unsupported"));
        purge.Setup(p => p.GetLargePayloadTombstonesAsync(It.IsAny<int>(), It.IsAny<DateTime>(), default))
            .ThrowsAsync(unsupported);
        purge.Setup(p => p.ReportLargePayloadPurgeResultsAsync(It.IsAny<IReadOnlyList<LargePayloadPurgeResult>>(), It.IsAny<DateTime>(), default))
            .ThrowsAsync(unsupported);
        Driver driver = new(new(20));
        ScheduleTaskAction activity = driver.SingleActivity(nameof(GetLargePayloadTombstonesActivity));
        ITaskActivity implementation = new GetLargePayloadTombstonesActivity(purge.Object, NullLogger<GetLargePayloadTombstonesActivity>.Instance);
        if (reportFailure)
        {
            driver.Complete(activity, new[] { new LargePayloadTombstone("correlation", "blob:v2:payload") });
            driver.Complete(driver.SingleActivity(nameof(DeleteExternalBlobActivity)), new[] { new BlobPurgeOutcome(LargePayloadPurgeDisposition.Deleted) });
            activity = driver.SingleActivity(nameof(ReportLargePayloadPurgeResultsActivity));
            implementation = new ReportLargePayloadPurgeResultsActivity(purge.Object, NullLogger<ReportLargePayloadPurgeResultsActivity>.Instance);
        }

        // Act
        ActivityExecutionResult activityResult = await driver.InvokeActivityAsync(activity, implementation);
        Assert.NotNull(activityResult.FailureDetails);
        Assert.True(activityResult.FailureDetails!.IsCausedBy<NotImplementedException>());
        driver.Fail(activity, activityResult.FailureDetails);

        // Assert
        Assert.Empty(driver.Result.Actions);
        Assert.Contains("\"Status\":\"BackendUnsupported\"", driver.Result.CustomStatus);
        Assert.Equal(driver.Snapshot(), driver.ReplaySnapshot());
        driver.Turn(Driver.Configure(71));
        Assert.Equal("71", driver.SingleActivity(nameof(GetLargePayloadTombstonesActivity)).Input);
    }

    [Fact]
    public async Task TransientActivityFailure_KeepsNativeRetryTimerAsync()
    {
        // Arrange
        Mock<ILargePayloadPurgeClient> purge = new(MockBehavior.Strict);
        RpcException unavailable = new(new Status(StatusCode.Unavailable, "unavailable"));
        purge.Setup(p => p.GetLargePayloadTombstonesAsync(It.IsAny<int>(), It.IsAny<DateTime>(), default)).ThrowsAsync(unavailable);
        Driver driver = new(new(20));
        ScheduleTaskAction fetch = driver.SingleActivity(nameof(GetLargePayloadTombstonesActivity));
        GetLargePayloadTombstonesActivity activity = new(purge.Object, NullLogger<GetLargePayloadTombstonesActivity>.Instance);

        // Act
        ActivityExecutionResult activityResult = await driver.InvokeActivityAsync(fetch, activity);
        Assert.NotNull(activityResult.FailureDetails);
        driver.Fail(fetch, activityResult.FailureDetails!);

        // Assert
        CreateTimerAction retry = Assert.IsType<CreateTimerAction>(Assert.Single(driver.Result.Actions));
        Assert.Equal(driver.Now.AddSeconds(15), retry.FireAt);
        Assert.Equal(driver.Snapshot(), driver.ReplaySnapshot());
    }

    [Fact]
    public void ConfigurationAndContinueAsNew_PreserveBufferedEventsAndStateThroughNativeReplay()
    {
        // Arrange
        Driver driver = new(new(100, 9));
        for (int i = 0; i < 5; i++)
        {
            driver.Complete(driver.SingleActivity(nameof(GetLargePayloadTombstonesActivity)), Array.Empty<LargePayloadTombstone>());
            CreateTimerAction timer = Assert.IsType<CreateTimerAction>(Assert.Single(driver.Result.Actions));
            if (i < 4)
            {
                driver.Turn(Driver.TimerFired(timer));
            }
        }

        // Act
        driver.Turn(Driver.Configure(700), Driver.Configure(800));
        CompleteOrchestrationAction completed = Assert.IsType<CompleteOrchestrationAction>(Assert.Single(driver.Result.Actions));

        // Assert
#pragma warning disable CS0618
        Assert.Equal(OrchestrationRuntimeStatus.ContinuedAsNew, completed.OrchestrationStatus);
#pragma warning restore CS0618
        BlobPurgeJobRunRequest next = JsonDataConverter.Default.Deserialize<BlobPurgeJobRunRequest>(completed.Result)!;
        Assert.Equal(new BlobPurgeJobRunRequest(700, 9), next);
        EventRaisedEvent carried = Assert.IsType<EventRaisedEvent>(Assert.Single(completed.CarryoverEvents!));
        Assert.Equal(BlobPurgeConstants.SetBatchSizeEvent, carried.Name);
        Assert.Equal("800", carried.Input);
        Assert.Equal(driver.Snapshot(), driver.ReplaySnapshot());
        Driver nextDriver = new(next, carried);
        nextDriver.Complete(nextDriver.SingleActivity(nameof(GetLargePayloadTombstonesActivity)), Array.Empty<LargePayloadTombstone>());
        Assert.Equal("800", nextDriver.SingleActivity(nameof(GetLargePayloadTombstonesActivity)).Input);
    }

    sealed class Driver
    {
        readonly List<HistoryEvent> history = [];
        readonly OrchestrationInstance instance = new(BlobPurgeConstants.OrchestratorInstanceId, "alternate-host");
        List<HistoryEvent> lastPast = [];
        List<HistoryEvent> lastNew = [];

        public Driver(BlobPurgeJobRunRequest input, params HistoryEvent[] events)
        {
            this.Turn(
            [
                new ExecutionStartedEvent(
                    -1,
                    this.Now,
                    nameof(BlobPurgeJobOrchestrator),
                    Version: string.Empty,
                    Input: JsonDataConverter.Default.Serialize(input),
                    OrchestrationInstance: this.instance),
                .. events,
            ]);
        }

        public DateTimeOffset Now { get; private set; } = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

        public OrchestrationExecutionResult Result { get; private set; } = null!;

        public static EventRaisedEvent Configure(int size) =>
            new(-1, default, BlobPurgeConstants.SetBatchSizeEvent, JsonDataConverter.Default.Serialize(size));

        public static TimerFiredEvent TimerFired(CreateTimerAction timer) =>
            new(-1, timer.FireAt, timer.FireAt, timer.Id);

        public ScheduleTaskAction SingleActivity(string name)
        {
            ScheduleTaskAction task = Assert.IsType<ScheduleTaskAction>(Assert.Single(this.Result.Actions));
            Assert.Equal(name, task.Name);
            Assert.Equal(string.Empty, task.Version);
            return task;
        }

        public Task<ActivityExecutionResult> InvokeActivityAsync(ScheduleTaskAction action, ITaskActivity implementation)
        {
            TaskActivityExecutor executor = new();
            ActivityExecutionRequest request = new(this.instance, action.Name, action.Version, action.Id, action.Input);
            return executor.ExecuteAsync(request, implementation);
        }

        public async Task RunActivityAsync(ScheduleTaskAction action, ITaskActivity implementation)
        {
            ActivityExecutionResult result = await this.InvokeActivityAsync(action, implementation);
            if (result.FailureDetails is not null)
            {
                this.Fail(action, result.FailureDetails);
            }
            else
            {
                this.Turn(new TaskCompletedEvent(-1, this.Now, action.Id, result.Result));
            }
        }

        public void Complete(ScheduleTaskAction action, object result) =>
            this.Turn(new TaskCompletedEvent(-1, this.Now, action.Id, JsonDataConverter.Default.Serialize(result)));

        public void Fail(ScheduleTaskAction action, TaskFailureDetails failureDetails) =>
            this.Turn(new TaskFailedEvent(-1, this.Now, action.Id, failureDetails));

        public string Snapshot() => Serialize(this.Result);

        public string ReplaySnapshot() => Serialize(this.Replay());

        public void Turn(params HistoryEvent[] events)
        {
            this.Now = events.OfType<TimerFiredEvent>().Select(e => e.FireAt).Append(this.Now.AddSeconds(1)).Max();
            this.lastPast = [.. this.history];
            this.lastNew = [new OrchestratorStartedEvent(-1, this.Now)];
            foreach (HistoryEvent item in events)
            {
                this.lastNew.Add(item with { Timestamp = this.Now });
            }

            this.Result = this.Replay();
            this.history.AddRange(this.lastNew);
            foreach (OrchestratorAction action in this.Result.Actions)
            {
                if (action is ScheduleTaskAction task)
                {
                    this.history.Add(new TaskScheduledEvent(task.Id, this.Now, task.Name, task.Version, task.Input));
                }
                else if (action is CreateTimerAction timer)
                {
                    this.history.Add(new TimerCreatedEvent(timer.Id, this.Now, timer.FireAt));
                }
            }

            this.history.Add(new OrchestratorCompletedEvent(-1, this.Now));
        }

        static string Serialize(OrchestrationExecutionResult result) =>
            JsonSerializer.Serialize(new
            {
                result.CustomStatus,
                Actions = result.Actions.Select(a => (object)a).ToArray(),
            });

        OrchestrationExecutionResult Replay()
        {
            OrchestrationRuntimeState state = new(this.lastPast);
            foreach (HistoryEvent item in this.lastNew)
            {
                state.AddEvent(item);
            }

            TaskOrchestrationExecutor executor = new(state, new BlobPurgeJobOrchestrator());
            return executor.Execute();
        }
    }
}
