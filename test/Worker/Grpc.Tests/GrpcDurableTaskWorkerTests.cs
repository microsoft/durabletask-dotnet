// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Channels;
using Azure;
using DurableTask.Core;
using DurableTask.Core.History;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Tests.Logging;
using Microsoft.DurableTask.Tracing;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Grpc.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Worker.Grpc.Tests;

public class GrpcDurableTaskWorkerTests
{
    const string Category = "Microsoft.DurableTask.Worker.Grpc";
    static readonly MethodInfo ExecuteAsyncMethod = typeof(GrpcDurableTaskWorker)
        .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo ApplySuccessfulRecreateMethod = typeof(GrpcDurableTaskWorker)
        .GetMethod("ApplySuccessfulRecreate", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo ProcessorExecuteAsyncMethod = typeof(GrpcDurableTaskWorker)
        .GetNestedType("Processor", BindingFlags.NonPublic)!
        .GetMethod("ExecuteAsync", BindingFlags.Instance | BindingFlags.Public)!;
    static readonly MethodInfo ProcessorConnectAsyncMethod = typeof(GrpcDurableTaskWorker)
        .GetNestedType("Processor", BindingFlags.NonPublic)!
        .GetMethod("ConnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo ProcessWorkItemsAsyncMethod = typeof(GrpcDurableTaskWorker)
        .GetNestedType("Processor", BindingFlags.NonPublic)!
        .GetMethod("ProcessWorkItemsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo DispatchWorkItemMethod = typeof(GrpcDurableTaskWorker)
        .GetNestedType("Processor", BindingFlags.NonPublic)!
        .GetMethod("DispatchWorkItem", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo TryRecreateChannelAsyncMethod = typeof(GrpcDurableTaskWorker)
        .GetMethod("TryRecreateChannelAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo BuildRuntimeStateMethod = typeof(GrpcDurableTaskWorker)
        .GetNestedType("Processor", BindingFlags.NonPublic)!
        .GetMethod("BuildRuntimeState", BindingFlags.Static | BindingFlags.NonPublic)!;
    static readonly MethodInfo GetPastEventsAsyncMethod = typeof(GrpcDurableTaskWorker)
        .GetNestedType("Processor", BindingFlags.NonPublic)!
        .GetMethod("GetPastEventsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo OnRunOrchestratorAsyncMethod = typeof(GrpcDurableTaskWorker)
        .GetNestedType("Processor", BindingFlags.NonPublic)!
        .GetMethod("OnRunOrchestratorAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Theory]
    [CombinatorialData]
    public async Task ProcessorExecuteAsync_HydrationFailure_AbandonsOnlyFailedDeliveryAsync(
        [CombinatorialValues(P.WorkItem.RequestOneofCase.ActivityRequest, P.WorkItem.RequestOneofCase.OrchestratorRequest,
            P.WorkItem.RequestOneofCase.EntityRequest, P.WorkItem.RequestOneofCase.EntityRequestV2)] P.WorkItem.RequestOneofCase kind,
        [CombinatorialValues(0, 403, 404)] int storageStatus,
        [CombinatorialValues(StatusCode.OK, StatusCode.NotFound, StatusCode.Unavailable, StatusCode.PermissionDenied)] StatusCode abandonStatus)
    {
        // Arrange
        const string Token = "test-blob://failed";
        P.WorkItem failed = kind switch
        {
            P.WorkItem.RequestOneofCase.ActivityRequest => new() { ActivityRequest = new P.ActivityRequest { Input = Token } },
            P.WorkItem.RequestOneofCase.OrchestratorRequest => new() { OrchestratorRequest = new P.OrchestratorRequest
            {
                NewEvents = { new P.HistoryEvent { ExecutionStarted = new P.ExecutionStartedEvent { Input = Token } } },
            } },
            P.WorkItem.RequestOneofCase.EntityRequest => new() { EntityRequest = new P.EntityBatchRequest { EntityState = Token } },
            _ => new() { EntityRequestV2 = new P.EntityRequest { EntityState = Token } },
        };
        failed.CompletionToken = "failed";
        Queue<P.WorkItem> deliveries = new([failed, new P.WorkItem { HealthPing = new P.HealthPing() }]);
        TaskCompletionSource pingDispatched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        P.WorkItem current = null!;
        Mock<IAsyncStreamReader<P.WorkItem>> reader = new();
        reader.SetupGet(r => r.Current).Returns(() => current);
        reader.Setup(r => r.MoveNext(It.IsAny<CancellationToken>())).Returns(async (CancellationToken cancellation) =>
        {
            if (deliveries.TryDequeue(out P.WorkItem? item))
            {
                current = item;
                return true;
            }

            pingDispatched.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellation);
            return false;
        });
        Mock<PayloadStore> store = new();
        store.Setup(s => s.IsKnownPayloadToken(It.IsAny<string>())).Returns((string value) => value == Token);
        Exception failure = storageStatus == 0 ? new IOException("Download failed.") : new RequestFailedException(storageStatus, "Download failed.");
        store.Setup(s => s.DownloadAsync(Token, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        string expectedOperation = kind switch
        {
            P.WorkItem.RequestOneofCase.ActivityRequest => "AbandonTaskActivityWorkItem",
            P.WorkItem.RequestOneofCase.OrchestratorRequest => "AbandonTaskOrchestratorWorkItem",
            _ => "AbandonTaskEntityWorkItem",
        };
        List<string> abandoned = [];
        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (_, _) => CreateServerStreamingCall(reader.Object))
        {
            UnaryResponse = (operation, request, _) =>
            {
                Assert.Equal(expectedOperation, operation);
                (string Token, object Reply) result = request switch
                {
                    P.AbandonActivityTaskRequest r => (r.CompletionToken, new P.AbandonActivityTaskResponse()),
                    P.AbandonOrchestrationTaskRequest r => (r.CompletionToken, new P.AbandonOrchestrationTaskResponse()),
                    P.AbandonEntityTaskRequest r => (r.CompletionToken, new P.AbandonEntityTaskResponse()),
                    _ => throw new InvalidOperationException($"Unexpected request {request.GetType()}."),
                };
                abandoned.Add(result.Token);
                if (abandonStatus != StatusCode.OK)
                {
                    throw new RpcException(new Status(abandonStatus, "Abandon failed."));
                }

                return Task.FromResult(result.Reply);
            },
        };
        GrpcDurableTaskWorkerOptions options = new();
        options.Internal.TransientRetryMaxAttempts = 1;
        options.Internal.ReconnectBackoffBase = options.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        object processor = CreateProcessor(CreateWorker(options), new P.TaskHubSidecarService.TaskHubSidecarServiceClient(
            invoker.Intercept(new AzureBlobPayloadsSideCarInterceptor(store.Object, new LargePayloadStorageOptions()))));
        using CancellationTokenSource shutdown = new();

        // Act
        Task<ProcessorExitReason> processing = InvokeProcessorExecuteAsync(processor, shutdown.Token);
        try
        {
            await pingDispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            shutdown.Cancel();
            await processing;
        }

        // Assert
        Assert.Equal(new[] { "failed" }, abandoned);
        Assert.Equal(abandonStatus is StatusCode.OK or StatusCode.NotFound ? 1 : 2, invoker.GetWorkItemsCallCount);
        store.Verify(s => s.DownloadAsync(Token, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(0, false)]
    public async Task ProcessWorkItemsAsync_FailedDeliveries_CountAsReceiptWithoutDispatchAsync(int failedCount, bool healthPing)
    {
        // Arrange
        P.WorkItem[] items = Enumerable.Range(0, failedCount).Select(index => new P.WorkItem
        {
            CompletionToken = $"failed-{index}",
            ActivityRequest = new P.ActivityRequest { Input = "missing-payload" },
        }).ToArray();
        if (healthPing)
        {
            items = [.. items, new P.WorkItem { HealthPing = new P.HealthPing() }];
        }

        Mock<PayloadStore> store = new();
        store.Setup(s => s.IsKnownPayloadToken("missing-payload")).Returns(true);
        store.Setup(s => s.DownloadAsync("missing-payload", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Download failed."));
        List<string> abandoned = [];
        int firstMessages = 0;
        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (_, _) => CreateServerStreamingCall(new SequenceAsyncStreamReader<P.WorkItem>(items)))
        {
            UnaryResponse = (operation, request, _) =>
            {
                Assert.Equal(1, firstMessages);
                Assert.Equal("AbandonTaskActivityWorkItem", operation);
                abandoned.Add(Assert.IsType<P.AbandonActivityTaskRequest>(request).CompletionToken);
                return Task.FromResult<object>(new P.AbandonActivityTaskResponse());
            },
        };
        int dispatched = 0;
        int poisoned = 0;
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.Internal.SilentDisconnectTimeout = TimeSpan.Zero;
        grpcOptions.ConfigureActivityNotification(_ => dispatched++);
        P.TaskHubSidecarService.TaskHubSidecarServiceClient client = new(invoker.Intercept(
            new AzureBlobPayloadsSideCarInterceptor(store.Object, new LargePayloadStorageOptions())));
        object processor = CreateProcessor(CreateWorker(grpcOptions), client);
        using AsyncServerStreamingCall<P.WorkItem> stream = client.GetWorkItems(new());

        // Act
        await (Task)ProcessWorkItemsAsyncMethod.Invoke(processor,
            [stream, null, CancellationToken.None, (Action)(() => firstMessages++), (Action)(() => poisoned++)])!;

        // Assert
        bool observed = failedCount > 0 || healthPing;
        Assert.Equal(observed ? 1 : 0, firstMessages);
        Assert.Equal(observed ? 0 : 1, poisoned);
        Assert.Equal(0, dispatched);
        Assert.Equal(Enumerable.Range(0, failedCount).Select(index => $"failed-{index}"), abandoned);
        Assert.Equal(1, invoker.GetWorkItemsCallCount);
    }

    [Fact]
    public async Task StreamRecovery_DrainsOtherHandlersAndCoalescesFailuresAsync()
    {
        // Arrange
        using WorkItemStreamRecovery recovery = new(Timeout.InfiniteTimeSpan);
        recovery.StartWorkItem();
        recovery.StartWorkItem();
        recovery.StartWorkItem();
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = recovery.ReadCancellation.Register(() => closed.TrySetResult());

        // Act
        recovery.RequestRecovery();
        recovery.FinishWorkItem();
        Assert.True(recovery.IsDraining);
        recovery.StopDispatching();
        recovery.RequestRecovery();
        recovery.FinishWorkItem();
        Assert.False(recovery.ReadCancellation.IsCancellationRequested);
        recovery.FinishWorkItem();

        // Assert
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamRecovery_DeadlineBoundsStalledReadOrHandlerAsync(bool stalledRead)
    {
        // Arrange
        using WorkItemStreamRecovery recovery = new(TimeSpan.Zero);
        recovery.StartWorkItem();
        if (!stalledRead)
        {
            recovery.StartWorkItem();
        }

        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = recovery.ReadCancellation.Register(() => closed.TrySetResult());

        // Act
        recovery.RequestRecovery();
        recovery.FinishWorkItem();
        if (!stalledRead)
        {
            recovery.StopDispatching();
        }

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        recovery.Dispose();

        // Assert: the deadline fired without the stalled participant, and a late failure is harmless.
        if (!stalledRead)
        {
            recovery.RequestRecovery();
            recovery.FinishWorkItem();
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ProcessorExecuteAsync_RecoversOnlyOnCompatibleBackendAsync(bool acceptAbandon, bool scheduler)
    {
        // Arrange: only the scheduler releases an unconfirmed delivery on stream disposal.
        const int maxAttempts = 3;
        P.WorkItem original = CreateRecoveryActivity("first-delivery");
        ConcurrentQueue<P.WorkItem> available = new([original]);
        int outstanding = 1;
        int unavailable = 1;
        int completionAttempts = 0;
        int abandonAttempts = 0;
        TaskCompletionSource pingDuringAbandon = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<P.ActivityResponse> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        void ReleaseOriginal()
        {
            if (Interlocked.Exchange(ref outstanding, 0) == 1)
            {
                P.WorkItem retry = original.Clone();
                retry.CompletionToken = "redelivery";
                available.Enqueue(retry);
            }
        }

        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (streamNumber, _) =>
            {
                P.WorkItem current = null!;
                Mock<IAsyncStreamReader<P.WorkItem>> reader = new();
                reader.As<IDisposable>().Setup(r => r.Dispose()).Callback(() =>
                {
                    if (streamNumber == 1 && scheduler)
                    {
                        ReleaseOriginal();
                    }
                });
                reader.SetupGet(r => r.Current).Returns(() => current);
                reader.Setup(r => r.MoveNext(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
                {
                    if (!available.TryDequeue(out P.WorkItem? item))
                    {
                        await Task.Delay(5, ct);

                        item = new P.WorkItem { HealthPing = new P.HealthPing() };
                        if (Volatile.Read(ref abandonAttempts) > 0)
                        {
                            pingDuringAbandon.TrySetResult();
                        }
                    }

                    current = item;
                    return true;
                });
                return CreateServerStreamingCall(reader.Object);
            })
        {
            UnaryResponse = async (_, request, options) =>
            {
                if (request is P.ActivityResponse response)
                {
                    if (Volatile.Read(ref unavailable) == 1)
                    {
                        Interlocked.Increment(ref completionAttempts);
                        throw new RpcException(new Status(StatusCode.Unavailable, "Completion unavailable"));
                    }

                    completed.TrySetResult(response);
                    return new P.CompleteTaskResponse();
                }

                Assert.Equal(original.CompletionToken, Assert.IsType<P.AbandonActivityTaskRequest>(request).CompletionToken);
                int attempt = Interlocked.Increment(ref abandonAttempts);
                await pingDuringAbandon.Task.WaitAsync(options.CancellationToken);
                if (!acceptAbandon && Volatile.Read(ref unavailable) == 1)
                {
                    if (attempt == maxAttempts)
                    {
                        Volatile.Write(ref unavailable, 0);
                        if (!scheduler)
                        {
                            // This backend retains outstanding work on disconnect. An unrelated
                            // delivery must still run on the original stream after the failure.
                            P.WorkItem unrelated = original.Clone();
                            unrelated.CompletionToken = "unrelated";
                            unrelated.ActivityRequest.OrchestrationInstance.InstanceId = "other-instance";
                            available.Enqueue(unrelated);
                        }
                    }

                    throw new RpcException(new Status(StatusCode.Unavailable, "Abandon unavailable"));
                }

                Volatile.Write(ref unavailable, 0);
                ReleaseOriginal();
                return new P.AbandonActivityTaskResponse();
            },
        };
        GrpcDurableTaskWorkerOptions options = new();
        if (scheduler)
        {
            options.ConfigureForAzureManaged();
        }

        options.Internal.TransientRetryMaxAttempts = maxAttempts;
        options.Internal.TransientRetryBackoffBase = options.Internal.TransientRetryBackoffCap = TimeSpan.Zero;
        options.Internal.ReconnectBackoffBase = options.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        options.Internal.SilentDisconnectTimeout = TimeSpan.Zero;
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        TestLogProvider logs = new(new NullOutput());
        DurableTaskWorkerOptions workerOptions = new() { Logging = { UseLegacyCategories = false } };
        GrpcDurableTaskWorker worker = CreateActivityWorker(options, workerOptions, new SimpleLoggerFactory(logs), services);
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(invoker));
        using CancellationTokenSource shutdown = new();

        // Act
        Task<ProcessorExitReason> processing = InvokeProcessorExecuteAsync(processor, shutdown.Token);
        P.ActivityResponse result;
        try
        {
            result = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            shutdown.Cancel();
            await processing;
        }

        // Assert
        Assert.Equal(maxAttempts, completionAttempts);
        Assert.Equal(acceptAbandon ? 1 : maxAttempts, abandonAttempts);
        bool expectReconnect = scheduler && !acceptAbandon;
        Assert.Equal(expectReconnect ? 2 : 1, invoker.GetWorkItemsCallCount);
        Assert.True(logs.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? entries));
        Assert.Equal(expectReconnect ? 1 : 0, entries.Count(l => l.EventId.Name == "ReconnectingAfterAbandonmentFailure"));
        Assert.Equal(scheduler ? "redelivery" : "unrelated", result.CompletionToken);
        Assert.Equal(scheduler ? "instance" : "other-instance", result.InstanceId);
        Assert.Equal("42", result.Result);
        Assert.Null(result.FailureDetails);
    }

    [Fact]
    public async Task Drain_LastHandlerFailsWhileReadIsPending_DrainsReturnedDeliveryAsync()
    {
        // Arrange: the failing handler is the only one registered when the read starts.
        using WorkItemStreamRecovery recovery = new(Timeout.InfiniteTimeSpan);
        recovery.StartWorkItem();
        TaskCompletionSource readPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<P.WorkItem> delivery = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> completing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<P.CompleteTaskResponse> ack = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedWorkItemReader reader = new(async (index, ct) =>
        {
            Assert.Equal(1, index);
            readPending.TrySetResult();
            return await delivery.Task.WaitAsync(ct);
        });
        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (_, _) => CreateServerStreamingCall(reader))
        {
            UnaryResponse = async (_, request, options) =>
            {
                completing.TrySetResult(Assert.IsType<P.ActivityResponse>(request).CompletionToken);
                return await ack.Task.WaitAsync(options.CancellationToken);
            },
        };
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        GrpcDurableTaskWorker worker = CreateActivityWorker(new(), new(), NullLoggerFactory.Instance, services);
        P.TaskHubSidecarService.TaskHubSidecarServiceClient client = new(invoker);
        using AsyncServerStreamingCall<P.WorkItem> stream = client.GetWorkItems(new());
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));

        // Act
        Task<WorkItemStreamOutcome> processing = (Task<WorkItemStreamOutcome>)ProcessWorkItemsAsyncMethod.Invoke(
            CreateProcessor(worker, client), [stream, recovery, timeout.Token, null, null])!;
        await readPending.Task.WaitAsync(timeout.Token);
        recovery.RequestRecovery();
        recovery.FinishWorkItem();
        delivery.SetResult(CreateRecoveryActivity("in-flight-read"));

        // Assert: the stream must stay open while the returned delivery is settling.
        try
        {
            Assert.Same(completing.Task, await Task.WhenAny(completing.Task, processing).WaitAsync(timeout.Token));
            Assert.Equal("in-flight-read", await completing.Task);
            await Assert.ThrowsAsync<TimeoutException>(() => processing.WaitAsync(TimeSpan.FromMilliseconds(150)));
        }
        finally
        {
            ack.TrySetResult(new P.CompleteTaskResponse());
        }

        Assert.Equal(WorkItemStreamOutcome.SettlementFailure, await processing.WaitAsync(timeout.Token));
        Assert.Equal(1, reader.ReadCount);
    }

    [Fact]
    public async Task DrainDeadline_CancelsPendingMoveNextAsRpcCancelledAsync()
    {
        // Arrange
        using WorkItemStreamRecovery recovery = new(TimeSpan.FromMilliseconds(20));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelledInMoveNext = false;
        ScriptedWorkItemReader reader = new(async (_, ct) =>
        {
            reading.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelledInMoveNext = true;
                throw new RpcException(new Status(StatusCode.Cancelled, "Local read cancelled"));
            }

            throw new InvalidOperationException("Expected pending read to be cancelled.");
        });
        using AsyncServerStreamingCall<P.WorkItem> stream = CreateServerStreamingCall(reader);
        object processor = CreateProcessor(CreateWorker(new()), new P.TaskHubSidecarService.TaskHubSidecarServiceClient(Mock.Of<CallInvoker>()));

        // Act
        Task<WorkItemStreamOutcome> processing = (Task<WorkItemStreamOutcome>)ProcessWorkItemsAsyncMethod.Invoke(
            processor, [stream, recovery, timeout.Token, null, null])!;
        await reading.Task.WaitAsync(timeout.Token);
        recovery.RequestRecovery();

        // Assert
        Assert.Equal(WorkItemStreamOutcome.SettlementFailure, await processing.WaitAsync(timeout.Token));
        Assert.True(cancelledInMoveNext);
    }

    [Theory]
    [InlineData(StatusCode.OK)]
    [InlineData(StatusCode.Unavailable)]
    [InlineData(StatusCode.NotFound)]
    public async Task FilterRejection_OnlyAbandonsNeverCompletesAsync(StatusCode abandonStatus)
    {
        // Arrange
        Mock<IOrchestrationFilter> filter = new();
        filter.Setup(f => f.IsOrchestrationValidAsync(It.IsAny<OrchestrationFilterParameters>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<bool>(false));
        List<string> operations = [];
        ScriptedWorkerCallInvoker invoker = new((_, _) => throw new NotSupportedException(), (_, _) => throw new NotSupportedException())
        {
            UnaryResponse = (method, _, _) =>
            {
                operations.Add(method);
                if (method == "CompleteOrchestratorTask")
                {
                    return Task.FromResult<object>(new P.CompleteTaskResponse());
                }

                if (abandonStatus != StatusCode.OK)
                {
                    throw new RpcException(new Status(abandonStatus, "Abandon did not confirm settlement"));
                }

                return Task.FromResult<object>(new P.AbandonOrchestrationTaskResponse());
            },
        };
        GrpcDurableTaskWorkerOptions options = new();
        options.Internal.TransientRetryMaxAttempts = 1;
        using WorkItemStreamRecovery recovery = new(Timeout.InfiniteTimeSpan);
        object processor = CreateProcessor(CreateWorker(options), new P.TaskHubSidecarService.TaskHubSidecarServiceClient(invoker), filter.Object);
        P.WorkItem delivery = new()
        {
            CompletionToken = "filtered",
            OrchestratorRequest = new P.OrchestratorRequest
            {
                InstanceId = "instance",
                NewEvents = { new P.HistoryEvent
                {
                    Timestamp = new Timestamp(),
                    ExecutionStarted = new P.ExecutionStartedEvent
                    {
                        Name = "Filtered", OrchestrationInstance = new P.OrchestrationInstance { InstanceId = "instance" },
                    },
                } },
            },
        };

        // Act
        await (Task)OnRunOrchestratorAsyncMethod.Invoke(processor, [delivery, recovery, CancellationToken.None])!;

        // Assert
        Assert.Equal(new[] { "AbandonTaskOrchestratorWorkItem" }, operations);
        Assert.Equal(abandonStatus != StatusCode.OK, recovery.IsDraining);
        filter.Verify(f => f.IsOrchestrationValidAsync(It.IsAny<OrchestrationFilterParameters>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UnconfirmedPayloadAbandon_DrainsAndCountsFailureBeforeOtherHandlerSettlesAsync()
    {
        // Arrange: hold B's completion open. Abandoning unreadable item A returns NotFound.
        // After B completes, the next stream gets the same error when it tries to abandon unreadable item C.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        TaskCompletionSource healthyPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drainStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource thirdStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<Xunit.Abstractions.ITestOutputHelper> output = new();
        output.Setup(o => o.WriteLine(It.Is<string>(s => s.Contains("Could not confirm work-item abandonment"))))
            .Callback(() => drainStarted.TrySetResult());
        TestLogProvider logs = new(output.Object);
        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (stream, _) => CreateServerStreamingCall(new ScriptedWorkItemReader(async (read, ct) =>
            {
                if (stream == 1 && read == 1)
                {
                    return CreateRecoveryActivity("B");
                }

                if (stream == 1)
                {
                    await healthyPending.Task.WaitAsync(ct);
                    throw new WorkItemPayloadException(CreateRecoveryActivity("A"), new IOException("Unreadable A"));
                }

                if (stream == 2)
                {
                    secondStream.TrySetResult();
                    throw new WorkItemPayloadException(CreateRecoveryActivity("C"), new IOException("Unreadable C"));
                }

                thirdStream.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            })))
        {
            UnaryResponse = async (_, request, call) =>
            {
                if (request is P.ActivityResponse { CompletionToken: "B" })
                {
                    healthyPending.SetResult();
                    await allowCompletion.Task.WaitAsync(call.CancellationToken);
                    return new P.CompleteTaskResponse();
                }

                Assert.IsType<P.AbandonActivityTaskRequest>(request);
                throw new RpcException(new Status(StatusCode.NotFound, "Not found"));
            },
        };
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        GrpcDurableTaskWorkerOptions options = new() { ReconnectOnUnconfirmedAbandonment = true };
        options.Internal.ReconnectBackoffBase = options.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        GrpcDurableTaskWorker worker = CreateActivityWorker(options, new() { Logging = { UseLegacyCategories = false } }, new SimpleLoggerFactory(logs), services);
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(invoker));

        // Act
        Task<ProcessorExitReason> processing = InvokeProcessorExecuteAsync(processor, timeout.Token);
        try
        {
            await drainStarted.Task.WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<TimeoutException>(() => secondStream.Task.WaitAsync(TimeSpan.FromMilliseconds(100)));
            allowCompletion.SetResult();
            await thirdStream.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            timeout.Cancel();
            await processing;
        }

        // Assert: A started a drain, B then settled, so C must start at attempt zero again.
        Assert.True(logs.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? entries));
        Assert.Equal(new[] { "Reconnect attempt 0 will retry after 0 ms.", "Reconnect attempt 0 will retry after 0 ms." },
            entries.Where(l => l.EventId.Name == "ReconnectBackoff").Take(2).Select(l => l.Message));
    }

    [Fact]
    public async Task SettlementReconnectBackoff_ResetsOnSettlementNotPingAsync()
    {
        // Arrange: each of the first two streams gets pings and an activity it cannot complete or abandon.
        // The third stream completes one activity, then cannot complete or abandon the next one.
        using CancellationTokenSource shutdown = new();
        TaskCompletionSource healthyHandlerFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource fourthStream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int accepted = 0;
        GrpcDurableTaskWorkerOptions options = new() { ReconnectOnUnconfirmedAbandonment = true };
        options.Internal.TransientRetryMaxAttempts = 1;
        options.Internal.ReconnectBackoffBase = options.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        options.ConfigureActivityNotification(phase =>
        {
            if (phase == ActivityNotificationPhase.Completed && Volatile.Read(ref accepted) == 1)
            {
                healthyHandlerFinished.TrySetResult();
            }
        });

        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (streamNumber, _) => CreateServerStreamingCall(new ScriptedWorkItemReader(async (read, ct) =>
            {
                if (streamNumber == 4)
                {
                    fourthStream.TrySetResult();
                }
                else if (read == 1)
                {
                    return new P.WorkItem { HealthPing = new P.HealthPing() };
                }
                else if (read == 2)
                {
                    return CreateRecoveryActivity(streamNumber == 3 ? "healthy" : "failed");
                }
                else if (streamNumber == 3 && read == 3)
                {
                    await healthyHandlerFinished.Task.WaitAsync(ct);
                    return CreateRecoveryActivity("failed");
                }

                await Task.Delay(5, ct);
                return new P.WorkItem { HealthPing = new P.HealthPing() };
            })))
        {
            UnaryResponse = (_, request, _) =>
            {
                if (request is P.ActivityResponse { CompletionToken: "healthy" })
                {
                    Volatile.Write(ref accepted, 1);
                    return Task.FromResult<object>(new P.CompleteTaskResponse());
                }

                throw new RpcException(new Status(StatusCode.PermissionDenied, "Settlement unavailable"));
            },
        };
        TestLogProvider logs = new(new NullOutput());
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        GrpcDurableTaskWorker worker = CreateActivityWorker(options, new() { Logging = { UseLegacyCategories = false } }, new SimpleLoggerFactory(logs), services);
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(invoker));

        // Act
        Task<ProcessorExitReason> processing = InvokeProcessorExecuteAsync(processor, shutdown.Token);
        try
        {
            await fourthStream.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            shutdown.Cancel();
            await processing;
        }

        // Assert: this test sets reconnect delays to zero, so check the attempt numbers in the log.
        Assert.True(logs.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? entries));
        Assert.Equal(new[]
        {
            "Reconnect attempt 0 will retry after 0 ms.",
            "Reconnect attempt 1 will retry after 0 ms.",
            "Reconnect attempt 0 will retry after 0 ms.",
        }, entries.Where(l => l.EventId.Name == "ReconnectBackoff").Take(3).Select(l => l.Message));
    }

    static P.WorkItem CreateRecoveryActivity(string token) => new()
    {
        CompletionToken = token,
        ActivityRequest = new P.ActivityRequest
        {
            Name = "MyActivity", TaskId = 42, Input = "42",
            OrchestrationInstance = new P.OrchestrationInstance { InstanceId = "instance" },
        },
    };

    [Fact]
    public async Task ExecuteAsync_ConnectFailureThreshold_RecreatesConfiguredChannel()
    {
        // Arrange
        CallbackHttpMessageHandler initialHandler = new((request, cancellationToken) =>
            Task.FromResult(CreateFailureResponse(StatusCode.Unavailable, "initial transport failure")));
        TaskCompletionSource recreatedTransportUsed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CallbackHttpMessageHandler recreatedHandler = new(async (request, cancellationToken) =>
        {
            recreatedTransportUsed.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return CreateFailureResponse(StatusCode.Cancelled, "recreated transport cancelled");
        });

        GrpcChannel currentChannel = CreateChannel("http://initial.worker.test", initialHandler);
        GrpcChannel recreatedChannel = CreateChannel("http://recreated.worker.test", recreatedHandler);
        GrpcDurableTaskWorkerOptions grpcOptions = new()
        {
            Channel = currentChannel,
        };
        grpcOptions.Internal.ChannelRecreateFailureThreshold = 2;
        grpcOptions.Internal.ReconnectBackoffBase = TimeSpan.Zero;
        grpcOptions.Internal.ReconnectBackoffCap = TimeSpan.Zero;

        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };
        TestLogProvider logProvider = new(new NullOutput());
        using CancellationTokenSource stoppingToken = new();
        int recreatorCalls = 0;
        grpcOptions.SetChannelRecreator((channel, ct) =>
        {
            recreatorCalls++;
            return Task.FromResult(recreatedChannel);
        });

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions, workerOptions, new SimpleLoggerFactory(logProvider));

        try
        {
            // Act
            Task executeTask = InvokeExecuteAsync(worker, stoppingToken.Token);
            await recreatedTransportUsed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stoppingToken.Cancel();
            await executeTask;

            // Assert
            recreatorCalls.Should().Be(1);
            initialHandler.CallCount.Should().Be(2);
            recreatedHandler.CallCount.Should().Be(1);
            logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
            logs!.Should().Contain(log =>
                log.Message.Contains("gRPC channel to backend has been recreated")
                && log.Message.Contains(recreatedChannel.Target));
        }
        finally
        {
            await DisposeChannelAsync(currentChannel);
            await DisposeChannelAsync(recreatedChannel);
        }
    }

    [Fact]
    public async Task ExecuteAsync_TransportResetDuringHello_RecreatesConfiguredChannel()
    {
        // Arrange
        CallbackHttpMessageHandler initialHandler = new((request, cancellationToken) =>
            throw new HttpRequestException(
                "connection reset by peer",
                new IOException("An existing connection was forcibly closed by the remote host.")));
        TaskCompletionSource recreatedTransportUsed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CallbackHttpMessageHandler recreatedHandler = new(async (request, cancellationToken) =>
        {
            recreatedTransportUsed.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return CreateFailureResponse(StatusCode.Cancelled, "recreated transport cancelled");
        });

        GrpcChannel currentChannel = CreateChannel("http://transport-reset.worker.test", initialHandler);
        GrpcChannel recreatedChannel = CreateChannel("http://recreated-after-reset.worker.test", recreatedHandler);
        GrpcDurableTaskWorkerOptions grpcOptions = new()
        {
            Channel = currentChannel,
        };
        grpcOptions.Internal.ChannelRecreateFailureThreshold = 1;
        grpcOptions.Internal.ReconnectBackoffBase = TimeSpan.Zero;
        grpcOptions.Internal.ReconnectBackoffCap = TimeSpan.Zero;

        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };
        TestLogProvider logProvider = new(new NullOutput());
        using CancellationTokenSource stoppingToken = new();
        int recreatorCalls = 0;
        grpcOptions.SetChannelRecreator((channel, ct) =>
        {
            recreatorCalls++;
            return Task.FromResult(recreatedChannel);
        });

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions, workerOptions, new SimpleLoggerFactory(logProvider));
        Task? executeTask = null;

        try
        {
            // Act
            executeTask = InvokeExecuteAsync(worker, stoppingToken.Token);
            await recreatedTransportUsed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stoppingToken.Cancel();
            await executeTask;

            // Assert
            recreatorCalls.Should().Be(1);
            initialHandler.CallCount.Should().Be(1);
            recreatedHandler.CallCount.Should().Be(1);
            logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
            logs!.Should().Contain(log => log.Message.Contains("gRPC channel to backend has been recreated"));
        }
        finally
        {
            stoppingToken.Cancel();
            if (executeTask is not null)
            {
                await executeTask;
            }

            await DisposeChannelAsync(currentChannel);
            await DisposeChannelAsync(recreatedChannel);
        }
    }

    [Fact]
    public async Task ProcessorExecuteAsync_SilentDisconnectBeforeFirstMessage_ReturnsChannelRecreateRequested()
    {
        // Arrange
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.Internal.ChannelRecreateFailureThreshold = 1;
        grpcOptions.Internal.ReconnectBackoffBase = TimeSpan.Zero;
        grpcOptions.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        grpcOptions.Internal.SilentDisconnectTimeout = TimeSpan.FromMilliseconds(100);

        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };
        TestLogProvider logProvider = new(new NullOutput());
        ScriptedWorkerCallInvoker callInvoker = new(
            helloFactory: static (callNumber, options) => CreateUnaryCall(Task.FromResult(new Empty())),
            getWorkItemsFactory: static (callNumber, options) => CreateServerStreamingCall(
                new HangingAsyncStreamReader<P.WorkItem>(throwAsRpc: true)));

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions, workerOptions, new SimpleLoggerFactory(logProvider));
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(callInvoker));

        // Act
        ProcessorExitReason reason = await InvokeProcessorExecuteAsync(processor, CancellationToken.None);

        // Assert
        reason.Should().Be(ProcessorExitReason.ChannelRecreateRequested);
        callInvoker.HelloCallCount.Should().Be(1);
        callInvoker.GetWorkItemsCallCount.Should().Be(1);
        logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
        logs!.Should().Contain(log => log.Message.Contains("Channel to backend has stopped receiving traffic"));
        logs.Should().Contain(log => log.Message.Contains("Recreating gRPC channel to backend"));
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 4)]
    public async Task WorkerHeartbeats_OpeningPingPreservesReconnectBackoffAsync(bool sendRegularPing, int expectedStreams)
    {
        // 1. Request a new channel after three consecutive failures.
        using CancellationTokenSource shutdown = new(TimeSpan.FromSeconds(5));
        GrpcDurableTaskWorkerOptions options = new();
        options.ConfigureForAzureManaged();
        options.Internal.ChannelRecreateFailureThreshold = 3;
        options.Internal.ReconnectBackoffBase = options.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        TestLogProvider logs = new(new NullOutput());
        GrpcDurableTaskWorker worker = CreateWorker(
            options,
            new DurableTaskWorkerOptions { Logging = { UseLegacyCategories = false } },
            new SimpleLoggerFactory(logs));

        // 2. Fail each stream after the opening ping. Only stream two may also send a regular ping.
        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (stream, _) => CreateServerStreamingCall(new ScriptedWorkItemReader((read, _) =>
            {
                if (stream > expectedStreams)
                {
                    shutdown.Cancel();
                }
                else if (read == 1)
                {
                    return Task.FromResult(OpeningPing($"stream-{stream}", TimeSpan.FromSeconds(30)));
                }
                else if (sendRegularPing && stream == 2 && read == 2)
                {
                    return Task.FromResult(new P.WorkItem { HealthPing = new() });
                }

                throw new RpcException(new Status(StatusCode.Unavailable, "Stream lost"));
            })));
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(invoker));
        ProcessorExitReason reason = await InvokeProcessorExecuteAsync(processor, shutdown.Token);

        // 3. Only the regular ping resets the failure count and retry attempt.
        Assert.Equal(ProcessorExitReason.ChannelRecreateRequested, reason);
        Assert.Equal(expectedStreams, invoker.GetWorkItemsCallCount);
        Assert.True(logs.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? entries));
        int[] expectedAttempts = sendRegularPing ? [0, 0, 1] : [0, 1];
        Assert.Equal(
            expectedAttempts.Select(attempt => $"Reconnect attempt {attempt} will retry after 0 ms."),
            entries.Where(entry => entry.EventId.Name == "ReconnectBackoff").Select(entry => entry.Message));
    }

    [Fact]
    public async Task WorkerHeartbeats_KeepSendingUntilTheStreamEndsAsync()
    {
        // 1. Open a scheduler stream with a token, then send an empty ping.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        using CancellationTokenSource shutdown = new();
        GrpcDurableTaskWorkerOptions options = new();
        options.ConfigureForAzureManaged();
        options.Internal.ReconnectBackoffBase = options.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        TimeSpan interval = TimeSpan.FromMilliseconds(50);
        TaskCompletionSource disconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Channel.CreateUnbounded<(string Token, CallOptions Options, TaskCompletionSource<object> Reply)>();
        ScriptedWorkerCallInvoker invoker = new(
            (_, _) => CreateUnaryCall(Task.FromResult(new Empty())),
            (stream, _) => CreateServerStreamingCall(new ScriptedWorkItemReader(async (read, ct) =>
            {
                if (read == 1)
                {
                    return OpeningPing($"stream-{stream}", interval);
                }

                if (read == 2)
                {
                    return new P.WorkItem { HealthPing = new() };
                }

                if (stream == 1)
                {
                    await disconnect.Task.WaitAsync(ct);
                    throw new RpcException(new Status(StatusCode.Unavailable, "Stream lost"));
                }

                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            })))
        {
            UnaryResponse = (_, request, call) =>
            {
                TaskCompletionSource<object> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
                P.WorkerHeartbeatRequest heartbeat = (P.WorkerHeartbeatRequest)request;
                calls.Writer.TryWrite((heartbeat.HeartbeatToken, call, reply));
                return reply.Task.WaitAsync(call.CancellationToken);
            },
        };
        TestLogProvider logs = new(new NullOutput());
        GrpcDurableTaskWorker worker = CreateWorker(
            options,
            new DurableTaskWorkerOptions { Logging = { UseLegacyCategories = false } },
            new SimpleLoggerFactory(logs));
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(invoker));
        Task<ProcessorExitReason> processing = InvokeProcessorExecuteAsync(processor, shutdown.Token);
        try
        {
            // 2. Reject two calls, fail one, then accept one on the same stream.
            foreach (bool? accepted in new bool?[] { false, false, null, true })
            {
                var heartbeat = await calls.Reader.ReadAsync(timeout.Token);
                Assert.Equal("stream-1", heartbeat.Token);
                Assert.NotNull(heartbeat.Options.Deadline);
                if (accepted.HasValue)
                {
                    heartbeat.Reply.SetResult(new P.WorkerHeartbeatResponse { Accepted = accepted.Value });
                }
                else
                {
                    heartbeat.Reply.SetException(new RpcException(new Status(StatusCode.Unavailable, "Heartbeat failed")));
                }
            }

            // 3. Hold a call past the next tick. No other heartbeat should start.
            var stalled = await calls.Reader.ReadAsync(timeout.Token);
            Assert.Equal("stream-1", stalled.Token);
            await Task.Delay(interval * 2, timeout.Token);
            Assert.False(calls.Reader.TryPeek(out _));

            // 4. Time out the call. The next heartbeat gets a full interval on the same stream.
            DateTime beforeRetry = DateTime.UtcNow;
            stalled.Reply.SetException(new RpcException(new Status(StatusCode.DeadlineExceeded, "Heartbeat timed out")));
            var pending = await calls.Reader.ReadAsync(timeout.Token);
            DateTime afterRetry = DateTime.UtcNow;
            Assert.Equal("stream-1", pending.Token);
            Assert.NotNull(pending.Options.Deadline);
            Assert.InRange(pending.Options.Deadline.Value, beforeRetry + interval, afterRetry + interval);
            Assert.Contains(P.WorkerCapability.Heartbeat, invoker.LastWorkItemsRequest!.Capabilities);
            Assert.Contains(P.WorkerCapability.HistoryStreaming, invoker.LastWorkItemsRequest.Capabilities);
            Assert.Equal(1, invoker.GetWorkItemsCallCount);

            // 5. Drop the stream during a call. The next stream must use its own token.
            disconnect.SetResult();
            var current = await calls.Reader.ReadAsync(timeout.Token);
            Assert.True(pending.Options.CancellationToken.IsCancellationRequested);
            Assert.Equal("stream-2", current.Token);
            Assert.Equal(2, invoker.GetWorkItemsCallCount);

            // 6. Shut down with the new heartbeat still pending.
            shutdown.Cancel();
            Assert.Equal(ProcessorExitReason.Shutdown, await processing.WaitAsync(timeout.Token));
            Assert.True(current.Options.CancellationToken.IsCancellationRequested);

            // 7. Warn once per failure reason and keep the token out of logs.
            Assert.True(logs.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? entries));
            string[] warnings = entries.Where(e => e.EventId.Name == "WorkerHeartbeatFailed").Select(e => e.Message).ToArray();
            Assert.Equal(3, warnings.Length);
            Assert.Contains("Rejected", warnings[0]);
            Assert.Contains("Unavailable", warnings[1]);
            Assert.Contains("DeadlineExceeded", warnings[2]);
            Assert.All(warnings, message => Assert.DoesNotContain("stream-1", message));
        }
        finally
        {
            shutdown.Cancel();
            await processing.WaitAsync(timeout.Token);
        }
    }

    static P.WorkItem OpeningPing(string token, TimeSpan interval) => new()
    {
        HealthPing = new P.HealthPing
        {
            HeartbeatToken = token,
            HeartbeatInterval = Duration.FromTimeSpan(interval),
        },
    };

    [Fact]
    public async Task ProcessorExecuteAsync_GracefulDrainAfterFirstMessage_ReconnectsWithoutChannelRecreate()
    {
        // Arrange
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.Internal.ChannelRecreateFailureThreshold = 1;
        grpcOptions.Internal.ReconnectBackoffBase = TimeSpan.Zero;
        grpcOptions.Internal.ReconnectBackoffCap = TimeSpan.Zero;
        grpcOptions.Internal.SilentDisconnectTimeout = TimeSpan.FromSeconds(5);

        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };
        TestLogProvider logProvider = new(new NullOutput());
        TaskCompletionSource secondStreamOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stoppingToken = new();

        ScriptedWorkerCallInvoker callInvoker = new(
            helloFactory: static (callNumber, options) => CreateUnaryCall(Task.FromResult(new Empty())),
            getWorkItemsFactory: (callNumber, options) =>
            {
                if (callNumber == 1)
                {
                    return CreateServerStreamingCall(
                        new SequenceAsyncStreamReader<P.WorkItem>(new P.WorkItem { HealthPing = new P.HealthPing() }));
                }

                secondStreamOpened.TrySetResult();
                return CreateServerStreamingCall(
                    new HangingAsyncStreamReader<P.WorkItem>(throwAsRpc: false));
            });

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions, workerOptions, new SimpleLoggerFactory(logProvider));
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(callInvoker));

        // Act
        Task<ProcessorExitReason> executeTask = InvokeProcessorExecuteAsync(processor, stoppingToken.Token);
        await secondStreamOpened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stoppingToken.Cancel();
        ProcessorExitReason reason = await executeTask;

        // Assert
        reason.Should().Be(ProcessorExitReason.Shutdown);
        callInvoker.HelloCallCount.Should().BeGreaterThanOrEqualTo(2);
        callInvoker.GetWorkItemsCallCount.Should().BeGreaterThanOrEqualTo(2);
        logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
        logs!.Should().Contain(log => log.Message.Contains("Work-item stream ended by the backend"));
        logs.Should().NotContain(log => log.Message.Contains("Recreating gRPC channel to backend"));
    }

    [Fact]
    public async Task DispatchWorkItem_ActivityRequest_NotifiesActivityStartAndCompletion()
    {
        // Arrange
        ConcurrentQueue<ActivityNotificationPhase> notifications = new();
        TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.ConfigureActivityNotification(phase =>
        {
            notifications.Enqueue(phase);
            if (phase == ActivityNotificationPhase.Completed)
            {
                completed.TrySetResult();
            }
        });

        P.WorkItem activityWorkItem = new()
        {
            ActivityRequest = new P.ActivityRequest
            {
                Name = "MyActivity",
                TaskId = 42,
                OrchestrationInstance = new P.OrchestrationInstance
                {
                    InstanceId = "instance1",
                    ExecutionId = "execution1",
                },
            },
            CompletionToken = "completion1",
        };

        GrpcDurableTaskWorker worker = CreateActivityWorker(grpcOptions);
        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        clientMock
            .Setup(client => client.CompleteActivityTaskAsync(
                It.IsAny<P.ActivityResponse>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns(CreateUnaryCall(Task.FromResult(new P.CompleteTaskResponse())));
        object processor = CreateProcessor(worker, clientMock.Object);

        // Act
        InvokeDispatchWorkItem(processor, activityWorkItem, CancellationToken.None);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        notifications.Should().Equal(ActivityNotificationPhase.Started, ActivityNotificationPhase.Completed);
    }

    [Fact]
    public async Task DispatchWorkItem_ActivityRequest_NotificationFailure_CompletesActivity()
    {
        // Arrange
        TaskCompletionSource activityCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.ConfigureActivityNotification(phase => throw new InvalidOperationException($"Notification failed: {phase}"));

        P.WorkItem activityWorkItem = new()
        {
            ActivityRequest = new P.ActivityRequest
            {
                Name = "MyActivity",
                TaskId = 42,
                OrchestrationInstance = new P.OrchestrationInstance
                {
                    InstanceId = "instance1",
                    ExecutionId = "execution1",
                },
            },
            CompletionToken = "completion1",
        };

        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };
        TestLogProvider logProvider = new(new NullOutput());
        GrpcDurableTaskWorker worker = CreateActivityWorker(grpcOptions, workerOptions, new SimpleLoggerFactory(logProvider));
        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        clientMock
            .Setup(client => client.CompleteActivityTaskAsync(
                It.IsAny<P.ActivityResponse>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => activityCompleted.TrySetResult())
            .Returns(CreateUnaryCall(Task.FromResult(new P.CompleteTaskResponse())));
        object processor = CreateProcessor(worker, clientMock.Object);

        // Act
        InvokeDispatchWorkItem(processor, activityWorkItem, CancellationToken.None);
        await activityCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        clientMock.VerifyAll();
        logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
        logs!.Should().Contain(log => log.Message.Contains("Activity notification callback failed for phase 'Started'"));
        logs.Should().Contain(log => log.Message.Contains("Activity notification callback failed for phase 'Completed'"));
    }

    // Keep listener tests in this class so xUnit serializes access to TraceHelper's process-wide ActivitySource.
    [Fact]
    public void EmitTraceActivitiesForNewEvents_NoActivityListeners_DoesNotEnumerateHistory()
    {
        // Arrange
        TraceHelper.HasListeners.Should().BeFalse();
        Mock<IEnumerable<P.HistoryEvent>> pastEvents = new(MockBehavior.Strict);
        Mock<IEnumerable<P.HistoryEvent>> newEvents = new(MockBehavior.Strict);

        // Act
        TraceHelper.EmitTraceActivitiesForNewEvents(
            "instance1", "TestOrchestration", pastEvents.Object, newEvents.Object);

        // Assert
        pastEvents.Verify(events => events.GetEnumerator(), Times.Never);
        newEvents.Verify(events => events.GetEnumerator(), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitTraceActivitiesForNewEvents_WithActivityListener_CorrelatesCompletions(bool failed)
    {
        // Arrange
        List<Activity> activities = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "Microsoft.DurableTask",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add,
        };
        ActivitySource.AddActivityListener(listener);
        P.WorkItem workItem = CreateOrchestratorWorkItem();
        if (failed)
        {
            workItem.OrchestratorRequest.NewEvents[0].TaskFailed = new P.TaskFailedEvent
            {
                TaskScheduledId = 1,
                FailureDetails = new P.TaskFailureDetails { ErrorType = "TaskError", ErrorMessage = "Task failed" },
            };
            workItem.OrchestratorRequest.NewEvents[1].SubOrchestrationInstanceFailed =
                new P.SubOrchestrationInstanceFailedEvent
                {
                    TaskScheduledId = 2,
                    FailureDetails = new P.TaskFailureDetails { ErrorType = "SubError", ErrorMessage = "Sub failed" },
                };
        }

        using Activity parent = new Activity("parent").Start();

        // Act
        TraceHelper.EmitTraceActivitiesForNewEvents(
            workItem.OrchestratorRequest.InstanceId,
            "TestOrchestration",
            workItem.OrchestratorRequest.PastEvents,
            workItem.OrchestratorRequest.NewEvents);

        // Assert
        activities.Should().HaveCount(2);
        activities.Select(activity => activity.OperationName).Should().Equal("activity:FirstScheduled", "orchestration:FirstSub");
        activities.Should().AllSatisfy(activity =>
        {
            activity.Kind.Should().Be(ActivityKind.Client);
            activity.ParentSpanId.Should().Be(parent.SpanId);
            activity.TraceId.Should().Be(parent.TraceId);
            activity.Status.Should().Be(failed
                ? System.Diagnostics.ActivityStatusCode.Error
                : System.Diagnostics.ActivityStatusCode.Unset);
        });
    }

    [Fact]
    public void EmitTraceActivitiesForNewEvents_WithoutCompletions_DoesNotEnumeratePastEvents()
    {
        // Arrange
        List<Activity> activities = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "Microsoft.DurableTask",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add,
        };
        ActivitySource.AddActivityListener(listener);
        Mock<IEnumerable<P.HistoryEvent>> pastEvents = new(MockBehavior.Strict);
        P.HistoryEvent[] newEvents =
        [
            new() { OrchestratorStarted = new P.OrchestratorStartedEvent() },
            new() { EventRaised = new P.EventRaisedEvent { Name = "external-event" } },
            new()
            {
                Timestamp = Timestamp.FromDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                TimerFired = new P.TimerFiredEvent
                {
                    TimerId = 1,
                    FireAt = Timestamp.FromDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                },
            },
        ];

        // Act
        TraceHelper.EmitTraceActivitiesForNewEvents("instance1", "TestOrchestration", pastEvents.Object, newEvents);

        // Assert
        pastEvents.Verify(events => events.GetEnumerator(), Times.Never);
        activities.Should().ContainSingle()
            .Which.OperationName.Should().Be("orchestration:TestOrchestration:timer");
    }

    [Fact]
    public async Task DispatchWorkItem_OrchestratorRequest_NoActivityListeners_CompletesWorkItem()
    {
        // Arrange
        TraceHelper.HasListeners.Should().BeFalse();

        P.WorkItem orchestratorWorkItem = CreateOrchestratorWorkItem();

        TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GrpcDurableTaskWorker worker = CreateActivityWorker(new GrpcDurableTaskWorkerOptions());
        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        clientMock
            .Setup(client => client.CompleteOrchestratorTaskAsync(
                It.IsAny<P.OrchestratorResponse>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => completed.TrySetResult())
            .Returns(CreateUnaryCall(Task.FromResult(new P.CompleteTaskResponse())));
        object processor = CreateProcessor(worker, clientMock.Object);

        // Act
        InvokeDispatchWorkItem(processor, orchestratorWorkItem, CancellationToken.None);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        clientMock.VerifyAll();
    }

    [Fact]
    public async Task DispatchWorkItem_OrchestratorRequest_WithActivityListener_DuplicateEventIds_AbandonsWorkItem()
    {
        // Arrange
        TaskCompletionSource<Activity> stoppedOrchestrationActivity = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "Microsoft.DurableTask",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "orchestration:TestOrchestration")
                {
                    stoppedOrchestrationActivity.TrySetResult(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        TraceHelper.HasListeners.Should().BeTrue();

        P.WorkItem orchestratorWorkItem = CreateOrchestratorWorkItemWithDuplicateEventIds();
        orchestratorWorkItem.OrchestratorRequest.PastEvents[0].ExecutionStarted.ParentTraceContext = new P.TraceContext
        {
            TraceParent = "00-11111111111111111111111111111111-2222222222222222-01",
        };

        TaskCompletionSource abandoned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestLogProvider logProvider = new(new NullOutput());
        GrpcDurableTaskWorker worker = CreateActivityWorker(
            new GrpcDurableTaskWorkerOptions(),
            new DurableTaskWorkerOptions { Logging = { UseLegacyCategories = false } },
            new SimpleLoggerFactory(logProvider));
        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        clientMock
            .Setup(client => client.AbandonTaskOrchestratorWorkItemAsync(
                It.Is<P.AbandonOrchestrationTaskRequest>(
                    request => request.CompletionToken == orchestratorWorkItem.CompletionToken),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => abandoned.TrySetResult())
            .Returns(CreateUnaryCall(Task.FromResult(new P.AbandonOrchestrationTaskResponse())));
        object processor = CreateProcessor(worker, clientMock.Object);

        // Act
        InvokeDispatchWorkItem(processor, orchestratorWorkItem, CancellationToken.None);
        await abandoned.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Activity stoppedActivity = await stoppedOrchestrationActivity.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stoppedActivity.Kind.Should().Be(ActivityKind.Server);
        logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
        logs!.Should().Contain(log => log.Exception is ArgumentException);
        clientMock.VerifyAll();
        clientMock.Verify(
            client => client.CompleteOrchestratorTaskAsync(
                It.IsAny<P.OrchestratorResponse>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    static P.WorkItem CreateOrchestratorWorkItemWithDuplicateEventIds()
    {
        P.WorkItem workItem = CreateOrchestratorWorkItem();
        workItem.OrchestratorRequest.PastEvents.Add(new P.HistoryEvent
        {
            EventId = 1,
            TaskScheduled = new P.TaskScheduledEvent { Name = "DuplicateScheduled" },
        });
        return workItem;
    }

    static P.WorkItem CreateOrchestratorWorkItem()
    {
        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance1",
            ExecutionId = "execution1",
        };
        request.PastEvents.Add(new P.HistoryEvent
        {
            EventId = -1,
            ExecutionStarted = new P.ExecutionStartedEvent
            {
                Name = "TestOrchestration",
                OrchestrationInstance = new P.OrchestrationInstance { InstanceId = "instance1", ExecutionId = "execution1" },
            },
        });
        request.PastEvents.Add(new P.HistoryEvent
        {
            EventId = 1,
            TaskScheduled = new P.TaskScheduledEvent { Name = "FirstScheduled" },
        });
        request.PastEvents.Add(new P.HistoryEvent
        {
            EventId = 2,
            SubOrchestrationInstanceCreated = new P.SubOrchestrationInstanceCreatedEvent
            {
                InstanceId = "sub1",
                Name = "FirstSub",
            },
        });
        request.NewEvents.Add(new P.HistoryEvent
        {
            EventId = 10,
            TaskCompleted = new P.TaskCompletedEvent { TaskScheduledId = 1 },
        });
        request.NewEvents.Add(new P.HistoryEvent
        {
            EventId = 11,
            SubOrchestrationInstanceCompleted = new P.SubOrchestrationInstanceCompletedEvent { TaskScheduledId = 2 },
        });

        return new P.WorkItem
        {
            OrchestratorRequest = request,
            CompletionToken = "completion1",
        };
    }

    [Fact]
    public async Task ProcessorExecuteAsync_HelloDeadlineExceeded_ReturnsChannelRecreateRequested()
    {
        // Arrange
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.SetHelloDeadline(TimeSpan.FromMilliseconds(123));
        grpcOptions.Internal.ChannelRecreateFailureThreshold = 1;
        grpcOptions.Internal.ReconnectBackoffBase = TimeSpan.Zero;
        grpcOptions.Internal.ReconnectBackoffCap = TimeSpan.Zero;

        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };
        TestLogProvider logProvider = new(new NullOutput());
        ScriptedWorkerCallInvoker callInvoker = new(
            helloFactory: static (callNumber, options) => CreateUnaryCall<Empty>(
                Task.FromException<Empty>(new RpcException(new Status(StatusCode.DeadlineExceeded, "hello timed out")))),
            getWorkItemsFactory: static (callNumber, options) => throw new InvalidOperationException("GetWorkItems should not be called."));

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions, workerOptions, new SimpleLoggerFactory(logProvider));
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(callInvoker));

        // Act
        ProcessorExitReason reason = await InvokeProcessorExecuteAsync(processor, CancellationToken.None);

        // Assert
        reason.Should().Be(ProcessorExitReason.ChannelRecreateRequested);
        callInvoker.HelloCallCount.Should().Be(1);
        callInvoker.GetWorkItemsCallCount.Should().Be(0);
        logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
        logs!.Should().Contain(log => log.Message.Contains("Hello handshake to backend timed out after 00:00:00.123"));
        logs.Should().Contain(log => log.Message.Contains("Recreating gRPC channel to backend"));
    }

    [Theory]
    [InlineData(StatusCode.Cancelled, "Durable Task gRPC worker has disconnected from gRPC server.")]
    [InlineData(StatusCode.Unauthenticated, "Authentication failed when connecting to backend. Will retry.")]
    [InlineData(StatusCode.NotFound, "Task hub NotFound. Will continue retrying.")]
    public async Task ProcessorExecuteAsync_NonPoisonHandshakeFailures_RetryWithoutChannelRecreate(
        StatusCode statusCode,
        string expectedLogMessage)
    {
        // Arrange
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.Internal.ChannelRecreateFailureThreshold = 1;
        grpcOptions.Internal.ReconnectBackoffBase = TimeSpan.Zero;
        grpcOptions.Internal.ReconnectBackoffCap = TimeSpan.Zero;

        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };
        TestLogProvider logProvider = new(new NullOutput());
        using CancellationTokenSource stoppingToken = new();

        ScriptedWorkerCallInvoker callInvoker = new(
            helloFactory: (callNumber, options) =>
            {
                if (callNumber == 2)
                {
                    stoppingToken.Cancel();
                }

                return CreateUnaryCall<Empty>(
                    Task.FromException<Empty>(new RpcException(new Status(statusCode, "hello failed"))));
            },
            getWorkItemsFactory: static (callNumber, options) => throw new InvalidOperationException("GetWorkItems should not be called."));

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions, workerOptions, new SimpleLoggerFactory(logProvider));
        object processor = CreateProcessor(worker, new P.TaskHubSidecarService.TaskHubSidecarServiceClient(callInvoker));

        // Act
        ProcessorExitReason reason = await InvokeProcessorExecuteAsync(processor, stoppingToken.Token);

        // Assert
        reason.Should().Be(ProcessorExitReason.Shutdown);
        callInvoker.HelloCallCount.Should().BeGreaterThanOrEqualTo(2);
        callInvoker.GetWorkItemsCallCount.Should().Be(0);
        logProvider.TryGetLogs(Category, out IReadOnlyCollection<LogEntry>? logs).Should().BeTrue();
        logs!.Should().Contain(log => log.Message.Contains(expectedLogMessage));
        logs.Should().NotContain(log => log.Message.Contains("Recreating gRPC channel to backend"));
    }

    [Fact]
    public async Task TryRecreateChannelAsync_ConfiguredRecreatorReturningSameChannel_DoesNotRecreate()
    {
        // Arrange
        GrpcChannel currentChannel = GrpcChannel.ForAddress("http://localhost:5003");
        GrpcDurableTaskWorkerOptions grpcOptions = new()
        {
            Channel = currentChannel,
        };

        GrpcChannel? observedChannel = null;
        grpcOptions.SetChannelRecreator((channel, ct) =>
        {
            observedChannel = channel;
            return Task.FromResult(channel);
        });

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions);

        try
        {
            // Act
            object result = await InvokeTryRecreateChannelAsync(worker, currentChannel);

            // Assert
            observedChannel.Should().BeSameAs(currentChannel);
            GetResultProperty<bool>(result, "Recreated").Should().BeFalse();
            GetResultProperty<GrpcChannel?>(result, "NewChannel").Should().BeNull();
            GetResultProperty<string?>(result, "NewAddress").Should().BeNull();
        }
        finally
        {
            await DisposeChannelAsync(currentChannel);
        }
    }

    [Fact]
    public async Task TryRecreateChannelAsync_ConfiguredRecreatorReturningDifferentChannel_DoesNotCarryForwardOldDisposable()
    {
        // Arrange
        GrpcChannel currentChannel = GrpcChannel.ForAddress("http://localhost:5004");
        GrpcChannel recreatedChannel = GrpcChannel.ForAddress("http://localhost:5005");
        GrpcDurableTaskWorkerOptions grpcOptions = new()
        {
            Channel = currentChannel,
        };
        grpcOptions.SetChannelRecreator((channel, ct) => Task.FromResult(recreatedChannel));

        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions);
        int disposeCalls = 0;
        AsyncDisposable currentWorkerOwnedDisposable = new(() =>
        {
            Interlocked.Increment(ref disposeCalls);
            return ValueTask.CompletedTask;
        });

        try
        {
            // Act
            object result = await InvokeTryRecreateChannelAsync(worker, currentWorkerOwnedDisposable, currentChannel);
            AsyncDisposable newDisposable = GetResultProperty<AsyncDisposable>(result, "NewWorkerOwnedDisposable");

            // Simulate the outer worker handoff.
            await currentWorkerOwnedDisposable.DisposeAsync();
            await newDisposable.DisposeAsync();

            // Assert
            GetResultProperty<bool>(result, "Recreated").Should().BeTrue();
            GetResultProperty<GrpcChannel?>(result, "NewChannel").Should().BeSameAs(recreatedChannel);
            Volatile.Read(ref disposeCalls).Should().Be(1);
        }
        finally
        {
            await DisposeChannelAsync(currentChannel);
            await DisposeChannelAsync(recreatedChannel);
        }
    }

    [Fact]
    public async Task ApplySuccessfulRecreate_DefersDisposalOfPreviousWorkerOwnedChannel()
    {
        // Arrange
        GrpcChannel currentChannel = GrpcChannel.ForAddress("http://localhost:5004");
        GrpcChannel recreatedChannel = GrpcChannel.ForAddress("http://localhost:5005");
        GrpcDurableTaskWorkerOptions grpcOptions = new()
        {
            Channel = currentChannel,
        };
        grpcOptions.SetChannelRecreator((channel, ct) => Task.FromResult(recreatedChannel));
        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions);

        int disposeCalls = 0;
        TaskCompletionSource disposalObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncDisposable disposable = new(() =>
        {
            Interlocked.Increment(ref disposeCalls);
            disposalObserved.TrySetResult();
            return ValueTask.CompletedTask;
        });

        CallInvoker callInvoker = currentChannel.CreateCallInvoker();
        string address = currentChannel.Target;
        GrpcChannel? latestObservedChannel = currentChannel;
        AsyncDisposable workerOwnedChannelDisposable = disposable;

        try
        {
            object result = await InvokeTryRecreateChannelAsync(worker, disposable, currentChannel);

            // Act
            InvokeApplySuccessfulRecreate(
                worker,
                result,
                ref callInvoker,
                ref address,
                ref latestObservedChannel,
                ref workerOwnedChannelDisposable,
                TimeSpan.FromMilliseconds(100));

            // Assert
            disposalObserved.Task.IsCompleted.Should().BeFalse();
            Volatile.Read(ref disposeCalls).Should().Be(0);
            address.Should().Be(recreatedChannel.Target);
            latestObservedChannel.Should().BeSameAs(recreatedChannel);
            await disposalObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Volatile.Read(ref disposeCalls).Should().Be(1);
        }
        finally
        {
            await DisposeChannelAsync(currentChannel);
            await DisposeChannelAsync(recreatedChannel);
        }
    }

    [Fact]
    public async Task ConnectAsync_VeryLargeHelloDeadline_UsesUtcMaxValueDeadline()
    {
        // Arrange
        GrpcDurableTaskWorkerOptions grpcOptions = new();
        grpcOptions.SetHelloDeadline(TimeSpan.MaxValue);
        GrpcDurableTaskWorker worker = CreateWorker(grpcOptions);
        RecordingCallInvoker callInvoker = new();
        P.TaskHubSidecarService.TaskHubSidecarServiceClient client = new(callInvoker);
        object processor = CreateProcessor(worker, client);

        // Act
        using AsyncServerStreamingCall<P.WorkItem> stream = await InvokeProcessorConnectAsync(processor);

        // Assert
        callInvoker.HelloDeadline.Should().HaveValue();
        DateTime deadline = callInvoker.HelloDeadline!.Value;
        deadline.Kind.Should().Be(DateTimeKind.Utc);
        deadline.Should().Be(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc));
    }

    [Fact]
    public async Task BuildRuntimeStateAsync_MultiChunkHistoryStream_MaterializesEventsInOrderAndClassifiesNewVsPast()
    {
        // Arrange — three chunks arriving over the StreamInstanceHistory call. Chunk boundaries are
        // arbitrary from the caller's perspective; the resulting runtime state must read as if all events
        // had arrived in a single chunk, in the same relative order, with past/new events kept distinct.
        P.HistoryEvent executionStarted = new()
        {
            EventId = -1,
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            ExecutionStarted = new P.ExecutionStartedEvent
            {
                Name = "TestOrchestration",
                Version = "1.0",
                OrchestrationInstance = new P.OrchestrationInstance
                {
                    InstanceId = "instance-1",
                    ExecutionId = "execution-1",
                },
            },
        };

        P.HistoryChunk[] chunks =
        {
            new() { Events = { executionStarted } },
            new() { Events = { CreateGenericEvent(1, "chunk-2-event-1"), CreateGenericEvent(2, "chunk-2-event-2") } },
            new() { Events = { CreateGenericEvent(3, "chunk-3-event-1") } },
        };

        SequenceAsyncStreamReader<P.HistoryChunk> reader = new(chunks);
        HistoryStreamCallInvoker callInvoker = new(reader);
        P.TaskHubSidecarService.TaskHubSidecarServiceClient client = new(callInvoker);
        GrpcDurableTaskWorker worker = CreateWorker(new GrpcDurableTaskWorkerOptions());
        object processor = CreateProcessor(worker, client);

        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance-1",
            ExecutionId = "execution-1",
            RequiresHistoryStreaming = true,
        };
        request.NewEvents.Add(CreateGenericEvent(4, "new-event"));

        // Act
        OrchestrationRuntimeState runtimeState = await InvokeBuildRuntimeStateAsync(
            processor, request, entityConversionState: null, CancellationToken.None);

        // Assert
        runtimeState.PastEvents.Should().HaveCount(4);
        runtimeState.PastEvents[0].Should().BeOfType<ExecutionStartedEvent>();
        ((GenericEvent)runtimeState.PastEvents[1]).Data.Should().Be("chunk-2-event-1");
        ((GenericEvent)runtimeState.PastEvents[2]).Data.Should().Be("chunk-2-event-2");
        ((GenericEvent)runtimeState.PastEvents[3]).Data.Should().Be("chunk-3-event-1");

        runtimeState.NewEvents.Should().HaveCount(1);
        ((GenericEvent)runtimeState.NewEvents[0]).Data.Should().Be("new-event");

        runtimeState.ExecutionStartedEvent.Should().NotBeNull();
        runtimeState.ExecutionStartedEvent!.Name.Should().Be("TestOrchestration");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnRunOrchestratorAsync_StreamingHistory_StartsTraceAndCorrelatesEvents(bool correlateEvents)
    {
        // Arrange
        const string ParentTraceId = "11111111111111111111111111111111";
        const string ParentSpanId = "2222222222222222";
        P.HistoryChunk startChunk = new()
            {
                Events =
                {
                    new P.HistoryEvent
                    {
                        Timestamp = Timestamp.FromDateTime(
                            new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                        ExecutionStarted = new P.ExecutionStartedEvent
                        {
                            Name = "TestOrchestration",
                            OrchestrationInstance = new P.OrchestrationInstance
                            {
                                InstanceId = "instance-1",
                                ExecutionId = "execution-1",
                            },
                            ParentTraceContext = new P.TraceContext
                            {
                                TraceParent = $"00-{ParentTraceId}-{ParentSpanId}-01",
                            },
                        },
                    },
                },
            };
        P.HistoryChunk schedulingChunk = new()
        {
            Events =
            {
                new P.HistoryEvent
                {
                    EventId = 1,
                    Timestamp = Timestamp.FromDateTime(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                    TaskScheduled = new P.TaskScheduledEvent { Name = "StreamedActivity" },
                },
                new P.HistoryEvent
                {
                    EventId = 2,
                    Timestamp = Timestamp.FromDateTime(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                    SubOrchestrationInstanceCreated = new P.SubOrchestrationInstanceCreatedEvent
                    {
                        Name = "StreamedSubOrchestration",
                        InstanceId = "child-instance",
                    },
                },
            },
        };
        SequenceAsyncStreamReader<P.HistoryChunk> historyReader = new(
            correlateEvents ? [startChunk, schedulingChunk] : [startChunk]);

        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        clientMock
            .Setup(client => client.StreamInstanceHistory(
                It.IsAny<P.StreamInstanceHistoryRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns(CreateServerStreamingCall(historyReader));
        clientMock
            .Setup(client => client.CompleteOrchestratorTaskAsync(
                It.IsAny<P.OrchestratorResponse>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns(CreateUnaryCall(Task.FromResult(new P.CompleteTaskResponse())));

        Mock<IDurableTaskFactory> factoryMock = new(MockBehavior.Strict);
        factoryMock
            .Setup(factory => factory.TryCreateOrchestrator(
                It.IsAny<TaskName>(),
                It.IsAny<IServiceProvider>(),
                out It.Ref<ITaskOrchestrator?>.IsAny))
            .Returns(false);
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        GrpcDurableTaskWorker worker = CreateWorker(
            new GrpcDurableTaskWorkerOptions(),
            new DurableTaskWorkerOptions(),
            NullLoggerFactory.Instance,
            factoryMock.Object,
            services);

        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance-1",
            ExecutionId = "execution-1",
            RequiresHistoryStreaming = true,
            NewEvents =
            {
                new P.HistoryEvent
                {
                    Timestamp = Timestamp.FromDateTime(
                        new DateTime(2025, 1, 1, 0, 0, 1, DateTimeKind.Utc)),
                    OrchestratorStarted = new P.OrchestratorStartedEvent(),
                },
            },
        };

        if (correlateEvents)
        {
            request.NewEvents.Add(new P.HistoryEvent
            {
                EventId = 3,
                Timestamp = Timestamp.FromDateTime(new DateTime(2025, 1, 1, 0, 0, 1, DateTimeKind.Utc)),
                TaskCompleted = new P.TaskCompletedEvent { TaskScheduledId = 1 },
            });
            request.NewEvents.Add(new P.HistoryEvent
            {
                EventId = 4,
                Timestamp = Timestamp.FromDateTime(new DateTime(2025, 1, 1, 0, 0, 1, DateTimeKind.Utc)),
                SubOrchestrationInstanceCompleted =
                    new P.SubOrchestrationInstanceCompletedEvent { TaskScheduledId = 2 },
            });
        }

        List<Activity> startedActivities = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "Microsoft.DurableTask",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => startedActivities.Add(activity),
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        await InvokeOnRunOrchestratorAsync(
            CreateProcessor(worker, clientMock.Object),
            request,
            "completion-token",
            CancellationToken.None);

        // Assert
        Activity orchestrationActivity = startedActivities.Should().ContainSingle(
            activity => activity.Kind == ActivityKind.Server
                && activity.OperationName == "orchestration:TestOrchestration").Subject;
        orchestrationActivity.TraceId.Should().Be(ActivityTraceId.CreateFromString(ParentTraceId.AsSpan()));
        orchestrationActivity.ParentSpanId.Should().Be(ActivitySpanId.CreateFromString(ParentSpanId.AsSpan()));
        if (correlateEvents)
        {
            foreach (string operationName in new[] { "activity:StreamedActivity", "orchestration:StreamedSubOrchestration" })
            {
                Activity scheduledActivity = startedActivities.Should().ContainSingle(
                    activity => activity.Kind == ActivityKind.Client
                        && activity.OperationName == operationName).Subject;
                scheduledActivity.ParentSpanId.Should().Be(orchestrationActivity.SpanId);
                scheduledActivity.TraceId.Should().Be(orchestrationActivity.TraceId);
            }
        }

        clientMock.Verify(client => client.StreamInstanceHistory(
            It.IsAny<P.StreamInstanceHistoryRequest>(),
            It.IsAny<Metadata>(),
            It.IsAny<DateTime?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        clientMock.VerifyAll();
        factoryMock.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnRunOrchestratorAsync_RewindRequest_CreatesFreshTraceContext(
        bool rewindHasParentTraceContext)
    {
        // Arrange
        const string ExecutionTraceId = "11111111111111111111111111111111";
        const string ExecutionParentSpanId = "2222222222222222";
        const string ExecutionTraceState = "execution=value";
        const string PreviousOrchestrationSpanId = "3333333333333333";
        const string RewindTraceId = "44444444444444444444444444444444";
        const string RewindParentSpanId = "5555555555555555";
        const string RewindTraceState = "rewind=value";

        P.ExecutionRewoundEvent rewindEvent = new() { Reason = "fixed" };
        if (rewindHasParentTraceContext)
        {
            rewindEvent.ParentTraceContext = new P.TraceContext
            {
                TraceParent = $"00-{RewindTraceId}-{RewindParentSpanId}-01",
                TraceState = RewindTraceState,
            };
        }

        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance-1",
            OrchestrationTraceContext = new P.OrchestrationTraceContext
            {
                SpanID = PreviousOrchestrationSpanId,
                SpanStartTime = Timestamp.FromDateTime(
                    new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            },
            PastEvents =
            {
                new P.HistoryEvent
                {
                    ExecutionStarted = new P.ExecutionStartedEvent
                    {
                        Name = "TestOrchestration",
                        OrchestrationInstance = new P.OrchestrationInstance
                        {
                            InstanceId = "instance-1",
                            ExecutionId = "execution-1",
                        },
                        ParentTraceContext = new P.TraceContext
                        {
                            TraceParent = $"00-{ExecutionTraceId}-{ExecutionParentSpanId}-01",
                            TraceState = ExecutionTraceState,
                        },
                    },
                },
                new P.HistoryEvent
                {
                    ExecutionCompleted = new P.ExecutionCompletedEvent
                    {
                        OrchestrationStatus = P.OrchestrationStatus.Failed,
                    },
                },
            },
            NewEvents =
            {
                new P.HistoryEvent
                {
                    OrchestratorStarted = new P.OrchestratorStartedEvent(),
                },
                new P.HistoryEvent
                {
                    ExecutionRewound = rewindEvent,
                },
            },
        };

        P.OrchestratorResponse? completedResponse = null;
        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        clientMock
            .Setup(client => client.CompleteOrchestratorTaskAsync(
                It.IsAny<P.OrchestratorResponse>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Callback<P.OrchestratorResponse, Metadata, DateTime?, CancellationToken>(
                (response, _, _, _) => completedResponse = response)
            .Returns(CreateUnaryCall(Task.FromResult(new P.CompleteTaskResponse())));

        Mock<IDurableTaskFactory> factoryMock = new(MockBehavior.Strict);
        GrpcDurableTaskWorker worker = CreateWorker(
            new GrpcDurableTaskWorkerOptions(),
            new DurableTaskWorkerOptions(),
            NullLoggerFactory.Instance,
            factoryMock.Object);

        Activity? rewindActivity = null;
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "Microsoft.DurableTask",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => rewindActivity = activity,
        };
        ActivitySource.AddActivityListener(listener);

        try
        {
            // Act
            await InvokeOnRunOrchestratorAsync(
                CreateProcessor(worker, clientMock.Object),
                request,
                "completion-token",
                CancellationToken.None);

            // Assert
            factoryMock.VerifyNoOtherCalls();
            completedResponse.Should().NotBeNull();
            rewindActivity.Should().NotBeNull();
            P.OrchestratorResponse response = completedResponse!;
            Activity activity = rewindActivity!;
            response.OrchestrationTraceContext.SpanID.Should().NotBeNullOrEmpty();
            response.OrchestrationTraceContext.SpanID.Should().NotBe(PreviousOrchestrationSpanId);
            response.OrchestrationTraceContext.SpanID.Should().Be(activity.SpanId.ToString());

            string expectedTraceId = rewindHasParentTraceContext ? RewindTraceId : ExecutionTraceId;
            string expectedParentSpanId =
                rewindHasParentTraceContext ? RewindParentSpanId : ExecutionParentSpanId;
            string expectedTraceState =
                rewindHasParentTraceContext ? RewindTraceState : ExecutionTraceState;
            activity.TraceId.Should().Be(ActivityTraceId.CreateFromString(expectedTraceId.AsSpan()));
            activity.ParentSpanId.Should().Be(
                ActivitySpanId.CreateFromString(expectedParentSpanId.AsSpan()));
            activity.TraceStateString.Should().Be(expectedTraceState);
            clientMock.VerifyAll();
        }
        finally
        {
            rewindActivity?.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnRunOrchestratorAsync_RewindRequest_ReturnsRewrittenHistory(
        bool rewindHasParentTraceContext)
    {
        // Arrange
        const string ExecutionTraceId = "11111111111111111111111111111111";
        const string ExecutionParentSpanId = "2222222222222222";
        const string ExecutionTraceState = "execution=value";
        const string SuccessfulChildSpanId = "3333333333333333";
        const string FailedChildSpanId = "4444444444444444";
        const string RewindTraceId = "55555555555555555555555555555555";
        const string RewindParentSpanId = "6666666666666666";
        const string RewindTraceState = "rewind=value";

        P.TraceContext? rewindParentTraceContext = rewindHasParentTraceContext
            ? new P.TraceContext
            {
                TraceParent = $"00-{RewindTraceId}-{RewindParentSpanId}-01",
                TraceState = RewindTraceState,
            }
            : null;

        P.HistoryEvent executionStarted = new()
        {
            EventId = -1,
            ExecutionStarted = new P.ExecutionStartedEvent
            {
                Name = "TestOrchestration",
                OrchestrationInstance = new P.OrchestrationInstance
                {
                    InstanceId = "instance-1",
                    ExecutionId = "old-execution",
                },
                ParentInstance = new P.ParentInstanceInfo
                {
                    OrchestrationInstance = new P.OrchestrationInstance
                    {
                        InstanceId = "parent-instance",
                        ExecutionId = "old-parent-execution",
                    },
                },
                ParentTraceContext = new P.TraceContext
                {
                    TraceParent = $"00-{ExecutionTraceId}-{ExecutionParentSpanId}-01",
                    TraceState = ExecutionTraceState,
                },
            },
        };
        P.HistoryEvent successfulChildCreated = new()
        {
            EventId = 4,
            SubOrchestrationInstanceCreated = new P.SubOrchestrationInstanceCreatedEvent
            {
                InstanceId = "successful-child",
                ParentTraceContext = new P.TraceContext
                {
                    TraceParent = $"00-{ExecutionTraceId}-{SuccessfulChildSpanId}-01",
                },
            },
        };
        P.HistoryEvent failedChildCreated = new()
        {
            EventId = 6,
            SubOrchestrationInstanceCreated = new P.SubOrchestrationInstanceCreatedEvent
            {
                InstanceId = "failed-child",
                ParentTraceContext = new P.TraceContext
                {
                    TraceParent = $"00-{ExecutionTraceId}-{FailedChildSpanId}-01",
                },
            },
        };
        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance-1",
            PastEvents =
            {
                executionStarted,
                new P.HistoryEvent
                {
                    EventId = 0,
                    TaskScheduled = new P.TaskScheduledEvent { Name = "SuccessfulActivity" },
                },
                new P.HistoryEvent
                {
                    EventId = 1,
                    TaskCompleted = new P.TaskCompletedEvent { TaskScheduledId = 0 },
                },
                new P.HistoryEvent
                {
                    EventId = 2,
                    TaskScheduled = new P.TaskScheduledEvent { Name = "FailedActivity" },
                },
                new P.HistoryEvent
                {
                    EventId = 3,
                    TaskFailed = new P.TaskFailedEvent { TaskScheduledId = 2 },
                },
                successfulChildCreated,
                new P.HistoryEvent
                {
                    EventId = 5,
                    SubOrchestrationInstanceCompleted =
                        new P.SubOrchestrationInstanceCompletedEvent { TaskScheduledId = 4 },
                },
                failedChildCreated,
                new P.HistoryEvent
                {
                    EventId = 7,
                    SubOrchestrationInstanceFailed =
                        new P.SubOrchestrationInstanceFailedEvent { TaskScheduledId = 6 },
                },
                new P.HistoryEvent
                {
                    EventId = 8,
                    ExecutionCompleted = new P.ExecutionCompletedEvent
                    {
                        OrchestrationStatus = P.OrchestrationStatus.Failed,
                    },
                },
            },
            NewEvents =
            {
                new P.HistoryEvent
                {
                    EventId = 9,
                    OrchestratorStarted = new P.OrchestratorStartedEvent(),
                },
                new P.HistoryEvent
                {
                    EventId = 10,
                    ExecutionRewound = new P.ExecutionRewoundEvent
                    {
                        Reason = "fixed",
                        ParentExecutionId = "new-parent-execution",
                        ParentTraceContext = rewindParentTraceContext,
                    },
                },
            },
        };

        P.OrchestratorResponse? completedResponse = null;
        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        clientMock
            .Setup(client => client.CompleteOrchestratorTaskAsync(
                It.IsAny<P.OrchestratorResponse>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Callback<P.OrchestratorResponse, Metadata, DateTime?, CancellationToken>(
                (response, _, _, _) => completedResponse = response)
            .Returns(CreateUnaryCall(Task.FromResult(new P.CompleteTaskResponse())));

        Mock<IDurableTaskFactory> factoryMock = new(MockBehavior.Strict);
        GrpcDurableTaskWorker worker = CreateWorker(
            new GrpcDurableTaskWorkerOptions(),
            new DurableTaskWorkerOptions(),
            NullLoggerFactory.Instance,
            factoryMock.Object);

        // Act
        await InvokeOnRunOrchestratorAsync(
            CreateProcessor(worker, clientMock.Object),
            request,
            "completion-token",
            CancellationToken.None);

        // Assert
        factoryMock.VerifyNoOtherCalls();
        P.OrchestratorAction action = completedResponse!.Actions.Should().ContainSingle().Subject;
        action.Id.Should().Be(-1);
        action.OrchestratorActionTypeCase.Should().Be(
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.RewindOrchestration);
        P.HistoryEvent[] newHistory = action.RewindOrchestration.NewHistory.ToArray();

        // Confirm the shape of the new history (failed tasks removed, etc.)
        newHistory.Should().HaveCount(8);
        newHistory.Should().NotContain(e =>
            e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.TaskFailed
            || e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceFailed
            || e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.ExecutionCompleted
            || (e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.TaskScheduled && e.EventId == 2));
        newHistory.Should().ContainSingle(e =>
            e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.TaskScheduled && e.EventId == 0);
        newHistory.Should().ContainSingle(e =>
            e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.TaskCompleted && e.EventId == 1);
        newHistory.Should().ContainSingle(e =>
            e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceCreated
            && e.EventId == 4);
        newHistory.Should().ContainSingle(e =>
            e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceCompleted
            && e.EventId == 5);
        newHistory.Should().ContainSingle(e =>
            e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.OrchestratorStarted
            && e.EventId == 9);

        // Confirm the new execution ID and trace state of the rewritten ExecutionStartedEvent
        P.ExecutionStartedEvent rewrittenStart = newHistory
            .Single(e => e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.ExecutionStarted)
            .ExecutionStarted;
        Guid.TryParseExact(
            rewrittenStart.OrchestrationInstance.ExecutionId,
            "N",
            out _).Should().BeTrue();
        rewrittenStart.OrchestrationInstance.ExecutionId.Should().NotBe("old-execution");
        rewrittenStart.ParentInstance.OrchestrationInstance.ExecutionId
            .Should().Be("new-parent-execution");
        rewrittenStart.ParentTraceContext.TraceParent.Should().Be(
            rewindParentTraceContext?.TraceParent
            ?? executionStarted.ExecutionStarted.ParentTraceContext.TraceParent);
        rewrittenStart.ParentTraceContext.TraceState.Should().Be(
            rewindParentTraceContext?.TraceState
            ?? executionStarted.ExecutionStarted.ParentTraceContext.TraceState);

        // Confirm the new trace information of the failed suborchestration
        P.SubOrchestrationInstanceCreatedEvent rewrittenFailedChild = newHistory
            .Single(e =>
                e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceCreated
                && e.EventId == 6)
            .SubOrchestrationInstanceCreated;
        ActivityContext.TryParse(
            rewrittenFailedChild.ParentTraceContext.TraceParent,
            rewrittenFailedChild.ParentTraceContext.TraceState,
            out ActivityContext failedChildTraceContext).Should().BeTrue();
        string expectedTraceId = rewindHasParentTraceContext ? RewindTraceId : ExecutionTraceId;
        string expectedTraceState = rewindHasParentTraceContext ? RewindTraceState : ExecutionTraceState;
        failedChildTraceContext.TraceId.Should().Be(
            ActivityTraceId.CreateFromString(expectedTraceId.AsSpan()));
        // A new span ID should be generated for the failed suborchestration
        failedChildTraceContext.SpanId.ToString().Should().NotBe(FailedChildSpanId);
        failedChildTraceContext.SpanId.ToString().Should().NotBe(ExecutionParentSpanId);
        failedChildTraceContext.SpanId.ToString().Should().NotBe(RewindParentSpanId);
        failedChildTraceContext.TraceFlags.Should().Be(ActivityTraceFlags.Recorded);
        failedChildTraceContext.TraceState.Should().Be(expectedTraceState);

        // For successful suborchestrations, their trace information should not be altered
        P.SubOrchestrationInstanceCreatedEvent rewrittenSuccessfulChild = newHistory
            .Single(e =>
                e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceCreated
                && e.EventId == 4)
            .SubOrchestrationInstanceCreated;
        rewrittenSuccessfulChild.ParentTraceContext.TraceParent
            .Should().Be(successfulChildCreated.SubOrchestrationInstanceCreated.ParentTraceContext.TraceParent);

        // Confirm the presence of the rewind event and its reason
        P.HistoryEvent rewindEvent = newHistory.Should().ContainSingle(e =>
            e.EventTypeCase == P.HistoryEvent.EventTypeOneofCase.ExecutionRewound
            && e.EventId == 10).Subject;
        rewindEvent.ExecutionRewound.Reason.Should().Be("fixed");

        // The original events should remain unaltered
        executionStarted.ExecutionStarted.OrchestrationInstance.ExecutionId.Should().Be("old-execution");
        executionStarted.ExecutionStarted.ParentInstance.OrchestrationInstance.ExecutionId
            .Should().Be("old-parent-execution");
        failedChildCreated.SubOrchestrationInstanceCreated.ParentTraceContext.TraceParent
            .Should().Be($"00-{ExecutionTraceId}-{FailedChildSpanId}-01");
        clientMock.VerifyAll();
    }

    [Fact]
    public async Task OnRunOrchestratorAsync_RewindRequestForNonFailedOrchestration_Throws()
    {
        // Arrange
        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance-1",
            PastEvents =
            {
                new P.HistoryEvent
                {
                    ExecutionStarted = new P.ExecutionStartedEvent
                    {
                        Name = "TestOrchestration",
                        OrchestrationInstance = new P.OrchestrationInstance
                        {
                            InstanceId = "instance-1",
                            ExecutionId = "execution-1",
                        },
                    },
                },
                new P.HistoryEvent
                {
                    ExecutionCompleted = new P.ExecutionCompletedEvent
                    {
                        OrchestrationStatus = P.OrchestrationStatus.Completed,
                    },
                },
            },
            NewEvents =
            {
                new P.HistoryEvent
                {
                    OrchestratorStarted = new P.OrchestratorStartedEvent(),
                },
                new P.HistoryEvent
                {
                    ExecutionRewound = new P.ExecutionRewoundEvent
                    {
                        Reason = "invalid rewind",
                    },
                },
            },
        };

        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        Mock<IDurableTaskFactory> factoryMock = new(MockBehavior.Strict);
        GrpcDurableTaskWorker worker = CreateWorker(
            new GrpcDurableTaskWorkerOptions(),
            new DurableTaskWorkerOptions(),
            NullLoggerFactory.Instance,
            factoryMock.Object);

        // Act
        Func<Task> act = () => InvokeOnRunOrchestratorAsync(
            CreateProcessor(worker, clientMock.Object),
            request,
            "completion-token",
            CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*ExecutionCompleted event to have status Failed*Completed*");
        factoryMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnRunOrchestratorAsync_RewindRequestWithoutExecutionStarted_Throws()
    {
        // Arrange
        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance-1",
            PastEvents =
            {
                new P.HistoryEvent
                {
                    ExecutionCompleted = new P.ExecutionCompletedEvent
                    {
                        OrchestrationStatus = P.OrchestrationStatus.Failed,
                    },
                },
            },
            NewEvents =
            {
                new P.HistoryEvent
                {
                    OrchestratorStarted = new P.OrchestratorStartedEvent(),
                },
                new P.HistoryEvent
                {
                    ExecutionRewound = new P.ExecutionRewoundEvent
                    {
                        Reason = "invalid rewind",
                    },
                },
            },
        };

        Mock<P.TaskHubSidecarService.TaskHubSidecarServiceClient> clientMock = new(
            MockBehavior.Strict,
            new object[] { Mock.Of<CallInvoker>() });
        Mock<IDurableTaskFactory> factoryMock = new(MockBehavior.Strict);
        GrpcDurableTaskWorker worker = CreateWorker(
            new GrpcDurableTaskWorkerOptions(),
            new DurableTaskWorkerOptions(),
            NullLoggerFactory.Instance,
            factoryMock.Object);

        // Act
        Func<Task> act = () => InvokeOnRunOrchestratorAsync(
            CreateProcessor(worker, clientMock.Object),
            request,
            "completion-token",
            CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no ExecutionStartedEvent*");
        factoryMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task BuildRuntimeStateAsync_HistoryStreamCanceledMidStream_PropagatesCancellation()
    {
        // Arrange — the second chunk read observes a canceled token. Cancellation must propagate out of
        // BuildRuntimeStateAsync rather than being swallowed while accumulating history chunks.
        using CancellationTokenSource cts = new();
        P.HistoryChunk firstChunk = new() { Events = { CreateGenericEvent(1, "chunk-1-event-1") } };
        CancelingAsyncStreamReader<P.HistoryChunk> reader = new(cts, firstChunk);
        HistoryStreamCallInvoker callInvoker = new(reader);
        P.TaskHubSidecarService.TaskHubSidecarServiceClient client = new(callInvoker);
        GrpcDurableTaskWorker worker = CreateWorker(new GrpcDurableTaskWorkerOptions());
        object processor = CreateProcessor(worker, client);

        P.OrchestratorRequest request = new()
        {
            InstanceId = "instance-1",
            ExecutionId = "execution-1",
            RequiresHistoryStreaming = true,
        };

        // Act
        Func<Task> act = () => InvokeBuildRuntimeStateAsync(
            processor, request, entityConversionState: null, cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task BuildRuntimeStateAsync_ManySingleEventChunks_DoesNotExhibitQuadraticListGrowth()
    {
        // Arrange — regression test for a prior bug where the accumulating list's Capacity was forced to
        // the exact running total on every chunk. That defeats List<T>'s own amortized (geometric)
        // doubling growth strategy: with many single-event chunks, it reallocates and copies the entire
        // list on *every* chunk, making history materialization quadratic again (the same class of bug
        // issue #772 originally fixed, just reintroduced via a different mechanism).
        //
        // Wall-clock timing assertions are flaky across machines/CI load, so instead this asserts on
        // bytes allocated, which cleanly separates the two regimes for a large enough event count:
        // amortized doubling growth allocates O(n) total across all chunks, while forcing Capacity to the
        // exact count per single-event chunk allocates O(n^2) (a sum-of-1..n series of full-list copies).
        const int eventCount = 5_000;

        P.HistoryEvent executionStarted = new()
        {
            EventId = -1,
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            ExecutionStarted = new P.ExecutionStartedEvent
            {
                Name = "TestOrchestration",
                Version = "1.0",
                OrchestrationInstance = new P.OrchestrationInstance
                {
                    InstanceId = "instance-1",
                    ExecutionId = "execution-1",
                },
            },
        };

        List<P.HistoryChunk> chunks = new(eventCount + 1) { new() { Events = { executionStarted } } };
        for (int i = 0; i < eventCount; i++)
        {
            // One event per chunk is the worst case for any strategy that resizes per chunk.
            chunks.Add(new P.HistoryChunk { Events = { CreateGenericEvent(i, $"event-{i}") } });
        }

        GrpcDurableTaskWorker worker = CreateWorker(new GrpcDurableTaskWorkerOptions());

        async Task<OrchestrationRuntimeState> RunAsync()
        {
            SequenceAsyncStreamReader<P.HistoryChunk> reader = new(chunks.ToArray());
            HistoryStreamCallInvoker callInvoker = new(reader);
            P.TaskHubSidecarService.TaskHubSidecarServiceClient client = new(callInvoker);
            object processor = CreateProcessor(worker, client);

            P.OrchestratorRequest request = new()
            {
                InstanceId = "instance-1",
                ExecutionId = "execution-1",
                RequiresHistoryStreaming = true,
            };

            return await InvokeBuildRuntimeStateAsync(
                processor, request, entityConversionState: null, CancellationToken.None);
        }

        // Warm up once (JIT/type initialization) before measuring allocations for the real run.
        await RunAsync();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        // Act
        OrchestrationRuntimeState runtimeState = await RunAsync();

        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        // Assert — functional correctness: all events materialized, in order.
        runtimeState.PastEvents.Should().HaveCount(eventCount + 1);
        runtimeState.PastEvents[0].Should().BeOfType<ExecutionStartedEvent>();
        ((GenericEvent)runtimeState.PastEvents[eventCount]).Data.Should().Be($"event-{eventCount - 1}");

        // Assert — performance: O(n) amortized list growth allocates on the order of a few hundred
        // kilobytes to a few megabytes for this input size (list growth plus per-event object overhead).
        // The prior per-chunk-exact-Capacity bug instead reallocates and copies the whole list on every
        // single-event chunk, which allocates on the order of n^2 * pointer-size bytes (~100+ MB for
        // n = 5,000) — orders of magnitude more. The threshold below is generous enough to avoid flakiness
        // from ordinary object/collection overhead while remaining far below the quadratic regime.
        allocatedBytes.Should().BeLessThan(
            50 * 1024 * 1024,
            "history materialization should not exhibit quadratic (O(n^2)) memory growth across many streamed chunks");
    }

    static P.HistoryEvent CreateGenericEvent(int eventId, string data)
    {
        return new P.HistoryEvent
        {
            EventId = eventId,
            Timestamp = Timestamp.FromDateTime(DateTime.UtcNow),
            GenericEvent = new P.GenericEvent { Data = data },
        };
    }

    [Fact]
    public void Constructor_StrictWorkerVersioningWithoutRegistryContents_DoesNotThrow()
    {
        // Arrange — combine UseVersioning(Strict) with multi-version registrations. Both are now part of
        // the same versioning feature: UseVersioning's match strategy decides which instance versions to
        // accept off the wire, and the per-task registry decides which implementation handles a surviving
        // work item. They no longer fail-fast at construction. Registry contents are not inspected here
        // (see VersionedClassSyntaxIntegrationTests for the runtime composition test).
        DurableTaskWorkerOptions workerOptions = new()
        {
            Versioning = new DurableTaskWorkerOptions.VersioningOptions
            {
                Version = "1",
                MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.Strict,
            },
            Logging = { UseLegacyCategories = false },
        };

        // Act
        Action act = () => CreateWorker(new GrpcDurableTaskWorkerOptions(), workerOptions, NullLoggerFactory.Instance);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_NoWorkerVersioningWithoutRegistryContents_DoesNotThrow()
    {
        // Arrange
        DurableTaskWorkerOptions workerOptions = new()
        {
            Logging = { UseLegacyCategories = false },
        };

        // Act
        Action act = () => CreateWorker(new GrpcDurableTaskWorkerOptions(), workerOptions, NullLoggerFactory.Instance);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_StrictWorkerVersioningOnly_DoesNotThrow()
    {
        // Arrange
        DurableTaskWorkerOptions workerOptions = new()
        {
            Versioning = new DurableTaskWorkerOptions.VersioningOptions
            {
                Version = "1",
                MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.Strict,
            },
            Logging = { UseLegacyCategories = false },
        };

        // Act
        Action act = () => CreateWorker(new GrpcDurableTaskWorkerOptions(), workerOptions, NullLoggerFactory.Instance);

        // Assert
        act.Should().NotThrow();
    }

    static GrpcDurableTaskWorker CreateWorker(GrpcDurableTaskWorkerOptions grpcOptions)
    {
        return CreateWorker(grpcOptions, new DurableTaskWorkerOptions(), NullLoggerFactory.Instance);
    }

    static GrpcDurableTaskWorker CreateWorker(
        GrpcDurableTaskWorkerOptions grpcOptions,
        DurableTaskWorkerOptions workerOptions,
        ILoggerFactory loggerFactory)
    {
        Mock<IDurableTaskFactory> factoryMock = new(MockBehavior.Strict);
        return CreateWorker(grpcOptions, workerOptions, loggerFactory, factoryMock.Object);
    }

    static GrpcDurableTaskWorker CreateWorker(
        GrpcDurableTaskWorkerOptions grpcOptions,
        DurableTaskWorkerOptions workerOptions,
        ILoggerFactory loggerFactory,
        IDurableTaskFactory factory)
    {
        return CreateWorker(grpcOptions, workerOptions, loggerFactory, factory, Mock.Of<IServiceProvider>());
    }

    static GrpcDurableTaskWorker CreateActivityWorker(GrpcDurableTaskWorkerOptions grpcOptions)
    {
        return CreateActivityWorker(grpcOptions, new DurableTaskWorkerOptions(), NullLoggerFactory.Instance);
    }

    static GrpcDurableTaskWorker CreateActivityWorker(
        GrpcDurableTaskWorkerOptions grpcOptions,
        DurableTaskWorkerOptions workerOptions,
        ILoggerFactory loggerFactory,
        IServiceProvider? services = null)
    {
        Mock<IDurableTaskFactory> factoryMock = new(MockBehavior.Strict);
        factoryMock
            .Setup(factory => factory.TryCreateActivity(
                It.Is<TaskName>(name => name.Name == "MyActivity"),
                It.IsAny<IServiceProvider>(),
                out It.Ref<ITaskActivity?>.IsAny))
            .Returns((TaskName name, IServiceProvider serviceProvider, out ITaskActivity? activity) =>
            {
                activity = new TestActivity();
                return true;
            });

        factoryMock
            .Setup(factory => factory.TryCreateOrchestrator(
                It.IsAny<TaskName>(),
                It.IsAny<IServiceProvider>(),
                out It.Ref<ITaskOrchestrator?>.IsAny))
            .Returns(false);

        return CreateWorker(
            grpcOptions,
            workerOptions,
            loggerFactory,
            factoryMock.Object,
            services ?? Mock.Of<IServiceProvider>());
    }

    static GrpcDurableTaskWorker CreateWorker(
        GrpcDurableTaskWorkerOptions grpcOptions,
        DurableTaskWorkerOptions workerOptions,
        ILoggerFactory loggerFactory,
        IDurableTaskFactory factory,
        IServiceProvider services)
    {
        return new GrpcDurableTaskWorker(
            name: "Test",
            factory: factory,
            grpcOptions: new OptionsMonitorStub<GrpcDurableTaskWorkerOptions>(grpcOptions),
            workerOptions: new OptionsMonitorStub<DurableTaskWorkerOptions>(workerOptions),
            services: services,
            loggerFactory: loggerFactory,
            orchestrationFilter: null,
            exceptionPropertiesProvider: null,
            workItemFiltersMonitor: null);
    }

    sealed class TestActivity : ITaskActivity
    {
        public System.Type InputType => typeof(object);

        public System.Type OutputType => typeof(object);

        public Task<object?> RunAsync(TaskActivityContext context, object? input)
        {
            return Task.FromResult<object?>(input);
        }
    }

    static Task InvokeExecuteAsync(GrpcDurableTaskWorker worker, CancellationToken cancellationToken)
    {
        return (Task)ExecuteAsyncMethod.Invoke(worker, new object?[] { cancellationToken })!;
    }

    static object CreateProcessor(GrpcDurableTaskWorker worker, P.TaskHubSidecarService.TaskHubSidecarServiceClient client, IOrchestrationFilter? filter = null)
    {
        System.Type processorType = typeof(GrpcDurableTaskWorker).GetNestedType("Processor", BindingFlags.NonPublic)!;
        return Activator.CreateInstance(
            processorType,
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            args: new object?[] { worker, client, filter, null },
            culture: null)!;
    }

    static async Task<AsyncServerStreamingCall<P.WorkItem>> InvokeProcessorConnectAsync(object processor)
    {
        Task task = (Task)ProcessorConnectAsyncMethod.Invoke(processor, new object?[] { CancellationToken.None })!;
        await task;
        return (AsyncServerStreamingCall<P.WorkItem>)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    static async Task<ProcessorExitReason> InvokeProcessorExecuteAsync(object processor, CancellationToken cancellationToken)
    {
        Task task = (Task)ProcessorExecuteAsyncMethod.Invoke(processor, new object?[] { cancellationToken })!;
        await task;
        return (ProcessorExitReason)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    static void InvokeDispatchWorkItem(object processor, P.WorkItem workItem, CancellationToken cancellationToken)
    {
        using WorkItemStreamRecovery recovery = new(TimeSpan.Zero);
        DispatchWorkItemMethod.Invoke(processor, [workItem, recovery, cancellationToken]);
    }

    static void InvokeApplySuccessfulRecreate(
        GrpcDurableTaskWorker worker,
        object result,
        ref CallInvoker callInvoker,
        ref string address,
        ref GrpcChannel? latestObservedChannel,
        ref AsyncDisposable workerOwnedChannelDisposable,
        TimeSpan deferredDisposeGracePeriod)
    {
        object?[] args = { result, callInvoker, address, latestObservedChannel, workerOwnedChannelDisposable, deferredDisposeGracePeriod };
        ApplySuccessfulRecreateMethod.Invoke(worker, args);
        callInvoker = (CallInvoker)args[1]!;
        address = (string)args[2]!;
        latestObservedChannel = (GrpcChannel?)args[3];
        workerOwnedChannelDisposable = (AsyncDisposable)args[4]!;
    }

    static async Task<object> InvokeTryRecreateChannelAsync(GrpcDurableTaskWorker worker, GrpcChannel currentChannel)
    {
        return await InvokeTryRecreateChannelAsync(worker, default, currentChannel);
    }

    static async Task<object> InvokeTryRecreateChannelAsync(
        GrpcDurableTaskWorker worker,
        AsyncDisposable currentWorkerOwnedDisposable,
        GrpcChannel currentChannel)
    {
        object?[] args = { CancellationToken.None, currentWorkerOwnedDisposable, currentChannel };
        Task task = (Task)TryRecreateChannelAsyncMethod.Invoke(worker, args)!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    static async Task<OrchestrationRuntimeState> InvokeBuildRuntimeStateAsync(
        object processor,
        P.OrchestratorRequest orchestratorRequest,
        object? entityConversionState,
        CancellationToken cancellationToken)
    {
        object result = GetPastEventsAsyncMethod.Invoke(
            processor, new object?[] { orchestratorRequest, cancellationToken })!;
        IReadOnlyList<P.HistoryEvent> pastEvents =
            await (ValueTask<IReadOnlyList<P.HistoryEvent>>)result;

        return (OrchestrationRuntimeState)BuildRuntimeStateMethod.Invoke(
            null, new object?[] { orchestratorRequest, pastEvents, entityConversionState })!;
    }

    static async Task InvokeOnRunOrchestratorAsync(
        object processor,
        P.OrchestratorRequest orchestratorRequest,
        string completionToken,
        CancellationToken cancellationToken)
    {
        Task task = (Task)OnRunOrchestratorAsyncMethod.Invoke(
            processor, new object?[] { new P.WorkItem { OrchestratorRequest = orchestratorRequest, CompletionToken = completionToken }, null, cancellationToken })!;
        await task;
    }

    static T GetResultProperty<T>(object result, string propertyName)
    {
        return (T)result.GetType().GetProperty(propertyName)!.GetValue(result)!;
    }

    static async ValueTask DisposeChannelAsync(GrpcChannel channel)
    {
        await channel.ShutdownAsync();
        channel.Dispose();
    }

    static GrpcChannel CreateChannel(string address, HttpMessageHandler handler)
    {
        return GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = handler,
        });
    }

    static HttpResponseMessage CreateFailureResponse(StatusCode statusCode, string detail)
    {
        HttpResponseMessage response = new(System.Net.HttpStatusCode.OK)
        {
            Version = new Version(2, 0),
            Content = new ByteArrayContent([]),
        };

        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
        response.TrailingHeaders.Add("grpc-status", ((int)statusCode).ToString());
        response.TrailingHeaders.Add("grpc-message", detail);
        return response;
    }

    static AsyncUnaryCall<TResponse> CreateUnaryCall<TResponse>(Task<TResponse> responseTask)
    {
        return new AsyncUnaryCall<TResponse>(
            responseTask,
            Task.FromResult(new Metadata()),
            () => new Status(StatusCode.OK, string.Empty),
            () => new Metadata(),
            () => { });
    }

    static AsyncServerStreamingCall<TResponse> CreateServerStreamingCall<TResponse>(IAsyncStreamReader<TResponse> reader)
    {
        return new AsyncServerStreamingCall<TResponse>(
            reader,
            Task.FromResult(new Metadata()),
            () => new Status(StatusCode.OK, string.Empty),
            () => new Metadata(),
            () => (reader as IDisposable)?.Dispose());
    }

    sealed class CallbackHttpMessageHandler : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback;
        int callCount;

        public CallbackHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback)
        {
            this.callback = callback;
        }

        public int CallCount => Volatile.Read(ref this.callCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.callCount);
            return this.callback(request, cancellationToken);
        }
    }

    sealed class RecordingCallInvoker : CallInvoker
    {
        public DateTime? HelloDeadline { get; private set; }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            throw new NotSupportedException();
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            if (method.FullName == "/TaskHubSidecarService/Hello")
            {
                this.HelloDeadline = options.Deadline;
                TResponse response = (TResponse)(object)new Empty();
                return new AsyncUnaryCall<TResponse>(
                    Task.FromResult(response),
                    Task.FromResult(new Metadata()),
                    () => new Status(StatusCode.OK, string.Empty),
                    () => new Metadata(),
                    () => { });
            }

            throw new NotSupportedException($"Unexpected unary method {method.FullName}.");
        }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            if (method.FullName == "/TaskHubSidecarService/GetWorkItems")
            {
                return new AsyncServerStreamingCall<TResponse>(
                    new EmptyAsyncStreamReader<TResponse>(),
                    Task.FromResult(new Metadata()),
                    () => new Status(StatusCode.OK, string.Empty),
                    () => new Metadata(),
                    () => { });
            }

            throw new NotSupportedException($"Unexpected server-streaming method {method.FullName}.");
        }

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            throw new NotSupportedException();
        }

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            throw new NotSupportedException();
        }
    }

    sealed class EmptyAsyncStreamReader<T> : IAsyncStreamReader<T>
    {
        public T Current => default!;

        public Task<bool> MoveNext(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    sealed class ScriptedWorkItemReader(Func<int, CancellationToken, Task<P.WorkItem>> read) : IAsyncStreamReader<P.WorkItem>
    {
        public P.WorkItem Current { get; private set; } = null!;

        public int ReadCount { get; private set; }

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            this.Current = await read(++this.ReadCount, cancellationToken);
            return true;
        }
    }

    sealed class SequenceAsyncStreamReader<T> : IAsyncStreamReader<T>
    {
        readonly Queue<T> items;

        public SequenceAsyncStreamReader(params T[] items)
        {
            this.items = new Queue<T>(items);
        }

        public T Current { get; private set; } = default!;

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (this.items.Count == 0)
            {
                return Task.FromResult(false);
            }

            this.Current = this.items.Dequeue();
            return Task.FromResult(true);
        }
    }

    sealed class HangingAsyncStreamReader<T> : IAsyncStreamReader<T>
    {
        readonly bool throwAsRpc;

        public HangingAsyncStreamReader(bool throwAsRpc)
        {
            this.throwAsRpc = throwAsRpc;
        }

        public T Current => default!;

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException) when (this.throwAsRpc)
            {
                throw new RpcException(new Status(StatusCode.Cancelled, "stream cancelled"));
            }

            return false;
        }
    }

    sealed class ScriptedWorkerCallInvoker : CallInvoker
    {
        readonly Func<int, CallOptions, AsyncUnaryCall<Empty>> helloFactory;
        readonly Func<int, CallOptions, AsyncServerStreamingCall<P.WorkItem>> getWorkItemsFactory;
        int helloCallCount;
        int getWorkItemsCallCount;

        public ScriptedWorkerCallInvoker(
            Func<int, CallOptions, AsyncUnaryCall<Empty>> helloFactory,
            Func<int, CallOptions, AsyncServerStreamingCall<P.WorkItem>> getWorkItemsFactory)
        {
            this.helloFactory = helloFactory;
            this.getWorkItemsFactory = getWorkItemsFactory;
        }

        public int HelloCallCount => Volatile.Read(ref this.helloCallCount);

        public int GetWorkItemsCallCount => Volatile.Read(ref this.getWorkItemsCallCount);

        public P.GetWorkItemsRequest? LastWorkItemsRequest { get; private set; }

        public Func<string, object, CallOptions, Task<object>>? UnaryResponse { get; init; }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            throw new NotSupportedException();
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            if (method.FullName == "/TaskHubSidecarService/Hello")
            {
                AsyncUnaryCall<Empty> call = this.helloFactory(Interlocked.Increment(ref this.helloCallCount), options);
                return (AsyncUnaryCall<TResponse>)(object)call;
            }

            if (this.UnaryResponse is { } respond)
            {
                return CreateUnaryCall(ResponseAsync());

                async Task<TResponse> ResponseAsync() => (TResponse)await respond(method.Name, request, options);
            }

            throw new NotSupportedException($"Unexpected unary method {method.FullName}.");
        }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            if (method.FullName == "/TaskHubSidecarService/GetWorkItems")
            {
                this.LastWorkItemsRequest = (P.GetWorkItemsRequest)(object)request;
                AsyncServerStreamingCall<P.WorkItem> call = this.getWorkItemsFactory(Interlocked.Increment(ref this.getWorkItemsCallCount), options);
                return (AsyncServerStreamingCall<TResponse>)(object)call;
            }

            throw new NotSupportedException($"Unexpected server-streaming method {method.FullName}.");
        }

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            throw new NotSupportedException();
        }

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            throw new NotSupportedException();
        }
    }

    sealed class HistoryStreamCallInvoker : CallInvoker
    {
        readonly IAsyncStreamReader<P.HistoryChunk> reader;

        public HistoryStreamCallInvoker(IAsyncStreamReader<P.HistoryChunk> reader)
        {
            this.reader = reader;
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            throw new NotSupportedException();
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            throw new NotSupportedException($"Unexpected unary method {method.FullName}.");
        }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            if (method.FullName == "/TaskHubSidecarService/StreamInstanceHistory")
            {
                return (AsyncServerStreamingCall<TResponse>)(object)CreateServerStreamingCall(this.reader);
            }

            throw new NotSupportedException($"Unexpected server-streaming method {method.FullName}.");
        }

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            throw new NotSupportedException();
        }

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            throw new NotSupportedException();
        }
    }

    sealed class CancelingAsyncStreamReader<T> : IAsyncStreamReader<T>
    {
        readonly CancellationTokenSource cancellationSource;
        readonly Queue<T> items;

        public CancelingAsyncStreamReader(CancellationTokenSource cancellationSource, params T[] items)
        {
            this.cancellationSource = cancellationSource;
            this.items = new Queue<T>(items);
        }

        public T Current { get; private set; } = default!;

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (this.items.Count > 0)
            {
                this.Current = this.items.Dequeue();
                return Task.FromResult(true);
            }

            // Simulate the underlying stream observing cancellation once the caller cancels mid-stream.
            this.cancellationSource.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(false);
        }
    }
}
