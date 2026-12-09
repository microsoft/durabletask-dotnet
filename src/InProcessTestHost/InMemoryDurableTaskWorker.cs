// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.DurableTask.Worker.Execution;
using Microsoft.DurableTask.Worker.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.DurableTask.Testing;

/// <summary>
/// Direct in-process <see cref="DurableTaskWorker"/> that reads native work items from
/// <see cref="InMemoryDurableTaskBackend"/> and executes them with <see cref="DurableTaskExecutor"/>
/// without requiring gRPC or protobuf.
/// </summary>
public sealed class InMemoryDurableTaskWorker : DurableTaskWorker
{
    readonly InMemoryDurableTaskBackend backend;
    readonly DurableTaskExecutor executor;
    readonly ILogger logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryDurableTaskWorker"/> class.
    /// </summary>
    /// <param name="name">The worker name.</param>
    /// <param name="factory">The durable task factory.</param>
    /// <param name="backend">The in-memory backend.</param>
    /// <param name="options">The worker options monitor.</param>
    /// <param name="services">The service provider.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    public InMemoryDurableTaskWorker(
        string name,
        IDurableTaskFactory factory,
        InMemoryDurableTaskBackend backend,
        IOptionsMonitor<DurableTaskWorkerOptions> options,
        IServiceProvider services,
        ILoggerFactory loggerFactory,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
        : base(name, factory)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        DurableTaskWorkerOptions workerOptions = options.Get(name);
        this.executor = new DurableTaskExecutor(factory, services, workerOptions, loggerFactory, exceptionPropertiesProvider);
        this.logger = loggerFactory.CreateLogger<InMemoryDurableTaskWorker>();
        this.ExceptionPropertiesProvider = exceptionPropertiesProvider;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (InMemoryWorkItem workItem in this.backend.ReadWorkItemsAsync(stoppingToken).ConfigureAwait(false))
            {
                _ = Task.Run(() => this.ProcessWorkItemAsync(workItem, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal worker shutdown.
        }
    }

    async Task ProcessWorkItemAsync(InMemoryWorkItem workItem, CancellationToken cancellationToken)
    {
        try
        {
            if (workItem.OrchestrationRequest is { } orchReq)
            {
                OrchestrationExecutionResult result = await this.executor
                    .ExecuteOrchestrationAsync(orchReq, cancellationToken)
                    .ConfigureAwait(false);
                this.backend.CompleteOrchestrationWorkItem(workItem.CompletionToken, result);
            }
            else if (workItem.ActivityRequest is { } actReq)
            {
                ActivityExecutionResult result = await this.executor
                    .ExecuteActivityAsync(actReq, cancellationToken)
                    .ConfigureAwait(false);
                this.backend.CompleteActivityWorkItem(workItem.CompletionToken, result);
            }
            else if (workItem.EntityBatchRequest is { } entityReq)
            {
                EntityBatchResult result = await this.executor
                    .ExecuteEntityBatchAsync(entityReq, cancellationToken)
                    .ConfigureAwait(false);
                this.backend.CompleteEntityWorkItem(workItem.CompletionToken, result);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.backend.AbandonWorkItem(workItem.CompletionToken);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Unhandled error processing in-memory work item.");
            this.backend.AbandonWorkItem(workItem.CompletionToken);
        }
    }
}
