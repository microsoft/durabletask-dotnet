// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.AzureManaged;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.AzureManaged;
using Microsoft.DurableTask.Worker.Grpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Grpc.Tests;

/// <summary>Exercises the worker's stream recovery against the DTS emulator.</summary>
[Trait("Category", "DtsEmulator")]
[Collection("DTS emulator")]
public sealed class DtsStreamRecoveryTests
{
    /// <summary>Verifies that a disconnected worker's old delivery cannot settle the replacement.</summary>
    [DtsEmulatorFact]
    public async Task ReconnectRedeliversActivityAndRejectsLateCompletionAsync()
    {
        // Arrange: fail the first delivery's settlement before it reaches the emulator.
        string connection = Environment.GetEnvironmentVariable(DtsEmulatorFactAttribute.ConnectionStringEnvironmentVariable)!;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(90));
        string instanceId = Guid.NewGuid().ToString("N");
        TaskName orchestration = nameof(ReconnectRedeliversActivityAndRejectsLateCompletionAsync);
        TaskName activity = $"{orchestration}_Activity";
        BlockFirstSettlement fault = new(instanceId);
        TaskCompletionSource redelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int executions = 0;
        using IHost host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddDurableTaskClient(builder => builder.UseDurableTaskScheduler(connection));
            services.AddDurableTaskWorker(builder =>
            {
                builder.AddTasks(tasks => tasks
                    .AddOrchestratorFunc<int>(orchestration, ctx => ctx.CallActivityAsync<int>(activity))
                    .AddActivityFunc<int>(activity, async _ =>
                    {
                        int attempt = Interlocked.Increment(ref executions);
                        if (attempt > 1)
                        {
                            redelivered.TrySetResult();
                            await release.Task.WaitAsync(timeout.Token);
                        }

                        return attempt;
                    }));
                builder.UseWorkItemFilters();
                builder.UseDurableTaskScheduler(connection);
                services.Configure<GrpcDurableTaskWorkerOptions>(builder.Name, options => options.Interceptors.Add(fault));
            });
        }).Build();

        await host.StartAsync(timeout.Token);
        try
        {
            // Act: keep the redelivery running while sending the old, otherwise valid completion
            // through the same worker channel, bypassing only the test interceptor.
            DurableTaskClient client = host.Services.GetRequiredService<DurableTaskClient>();
            await client.ScheduleNewOrchestrationInstanceAsync(
                orchestration, new StartOrchestrationOptions { InstanceId = instanceId }, timeout.Token);
            await redelivered.Task.WaitAsync(timeout.Token);
            Assert.True(fault.AbandonBlocked);
            Assert.True(fault.StreamCount >= 2);
            P.ActivityResponse original = Assert.IsType<P.ActivityResponse>(fault.FirstResponse);
            Assert.False(string.IsNullOrEmpty(original.CompletionToken));
            var options = host.Services.GetRequiredService<IOptions<GrpcDurableTaskWorkerOptions>>().Value;
            P.TaskHubSidecarService.TaskHubSidecarServiceClient sidecar = new(options.Channel!);
            RpcException stale = await Assert.ThrowsAsync<RpcException>(() =>
                sidecar.CompleteActivityTaskAsync(original, cancellationToken: timeout.Token).ResponseAsync);

            // Assert: the old token cannot settle the replacement, but its own completion succeeds.
            Assert.Equal(StatusCode.NotFound, stale.StatusCode);
            release.SetResult();
            OrchestrationMetadata result = await client.WaitForInstanceCompletionAsync(
                instanceId, getInputsAndOutputs: true, timeout.Token);
            Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
            Assert.Equal(2, result.ReadOutputAs<int>());
            Assert.False(string.IsNullOrEmpty(fault.ReplacementToken));
            Assert.NotEqual(original.CompletionToken, fault.ReplacementToken);
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync();
        }
    }

    sealed class BlockFirstSettlement(string instanceId) : Interceptor
    {
        int streams;

        public int StreamCount => Volatile.Read(ref this.streams);

        public P.ActivityResponse? FirstResponse { get; private set; }

        public string? ReplacementToken { get; private set; }

        public bool AbandonBlocked { get; private set; }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
            TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
            AsyncServerStreamingCallContinuation<TRequest, TResponse> continuation)
        {
            if (request is P.GetWorkItemsRequest)
            {
                Interlocked.Increment(ref this.streams);
            }

            return continuation(request, context);
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request, ClientInterceptorContext<TRequest, TResponse> context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            if (request is P.ActivityResponse response && response.InstanceId == instanceId)
            {
                this.FirstResponse ??= response.Clone();
                if (response.CompletionToken == this.FirstResponse.CompletionToken)
                {
                    throw new RpcException(new Status(StatusCode.PermissionDenied, "Injected completion failure"));
                }

                this.ReplacementToken = response.CompletionToken;
            }
            else if (request is P.AbandonActivityTaskRequest abandon && abandon.CompletionToken == this.FirstResponse?.CompletionToken)
            {
                this.AbandonBlocked = true;
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Injected abandonment failure"));
            }

            return continuation(request, context);
        }
    }
}
