// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Native execution contract used by workers and custom in-process runtimes to invoke registered
/// orchestrators, activities, and entities without requiring gRPC or protobuf.
/// </summary>
public interface IDurableTaskExecutor
{
    /// <summary>
    /// Executes one orchestration turn for the supplied native request.
    /// </summary>
    /// <param name="request">The orchestration execution request.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The immutable <see cref="OrchestrationExecutionResult"/>.</returns>
    Task<OrchestrationExecutionResult> ExecuteOrchestrationAsync(
        OrchestrationExecutionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes one activity invocation for the supplied native request.
    /// </summary>
    /// <param name="request">The activity execution request.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The immutable <see cref="ActivityExecutionResult"/>.</returns>
    Task<ActivityExecutionResult> ExecuteActivityAsync(
        ActivityExecutionRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes one entity operation batch for the supplied native request.
    /// </summary>
    /// <param name="request">The entity batch request.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The immutable <see cref="EntityBatchResult"/>.</returns>
    Task<EntityBatchResult> ExecuteEntityBatchAsync(
        EntityBatchRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IDurableTaskExecutor"/> backed by <see cref="IDurableTaskFactory"/>,
/// dependency injection scopes, and the native .NET execution engines.
/// </summary>
public sealed class DurableTaskExecutor : IDurableTaskExecutor
{
    readonly IDurableTaskFactory factory;
    readonly IServiceProvider services;
    readonly DurableTaskWorkerOptions options;
    readonly ILoggerFactory loggerFactory;
    readonly IExceptionPropertiesProvider? exceptionPropertiesProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="DurableTaskExecutor"/> class.
    /// </summary>
    /// <param name="factory">The task factory containing registered orchestrators, activities, and entities.</param>
    /// <param name="services">The service provider used to create per-execution DI scopes.</param>
    /// <param name="options">Optional worker options.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    public DurableTaskExecutor(
        IDurableTaskFactory factory,
        IServiceProvider services,
        DurableTaskWorkerOptions? options = null,
        ILoggerFactory? loggerFactory = null,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
    {
        this.factory = Check.NotNull(factory);
        this.services = Check.NotNull(services);
        this.options = options ?? new DurableTaskWorkerOptions();
        this.loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        this.exceptionPropertiesProvider = exceptionPropertiesProvider;
    }

    /// <inheritdoc/>
    public async Task<OrchestrationExecutionResult> ExecuteOrchestrationAsync(
        OrchestrationExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(request);

        OrchestrationRuntimeState runtimeState = new(request.PastEvents);
        foreach (HistoryEvent newEvent in request.NewEvents)
        {
            runtimeState.AddEvent(newEvent);
        }

        if (!runtimeState.IsValid)
        {
            throw new InvalidOperationException("The provided orchestration history was incomplete.");
        }

        TaskName name = new(runtimeState.Name);
        TaskVersion requestedVersion = string.IsNullOrWhiteSpace(runtimeState.Version)
            ? default
            : new TaskVersion(runtimeState.Version);

        await using AsyncServiceScope scope = this.services.CreateAsyncScope();
        bool found = this.factory.TryCreateOrchestrator(name, requestedVersion, scope.ServiceProvider, out ITaskOrchestrator? orchestrator);

        if (!found || orchestrator is null)
        {
            string versionText = requestedVersion.Version;
            TaskFailureDetails failureDetails = new(
                ErrorType: "OrchestratorTaskNotFound",
                ErrorMessage: string.IsNullOrEmpty(versionText)
                    ? $"No orchestrator task named '{name}' was found."
                    : $"No orchestrator task named '{name}' with version '{versionText}' was found.",
                StackTrace: null,
                InnerFailure: null,
                Properties: null,
                IsNonRetriable: true);

            return new OrchestrationExecutionResult(
                Actions:
                [
                    new CompleteOrchestrationAction(
                        Id: 0,
                        OrchestrationStatus: OrchestrationRuntimeStatus.Failed,
                        Result: failureDetails.ErrorMessage,
                        FailureDetails: failureDetails),
                ],
                IsCompleted: true);
        }

        TaskOrchestrationExecutor executor = new(
            runtimeState,
            orchestrator,
            this.options,
            this.loggerFactory,
            request.Properties,
            this.exceptionPropertiesProvider);

        return executor.Execute();
    }

    /// <inheritdoc/>
    public async Task<ActivityExecutionResult> ExecuteActivityAsync(
        ActivityExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(request);

        TaskName name = new(request.Name);
        TaskVersion requestedVersion = string.IsNullOrWhiteSpace(request.Version)
            ? default
            : new TaskVersion(request.Version);

        await using AsyncServiceScope scope = this.services.CreateAsyncScope();
        bool found = this.factory.TryCreateActivity(name, requestedVersion, scope.ServiceProvider, out ITaskActivity? activity);

        if (!found || activity is null)
        {
            string versionText = requestedVersion.Version;
            TaskFailureDetails failureDetails = new(
                ErrorType: "ActivityTaskNotFound",
                ErrorMessage: string.IsNullOrEmpty(versionText)
                    ? $"No activity task named '{name}' was found."
                    : $"No activity task named '{name}' with version '{versionText}' was found.",
                StackTrace: null,
                InnerFailure: null,
                Properties: null,
                IsNonRetriable: true);

            return new ActivityExecutionResult(FailureDetails: failureDetails);
        }

        TaskActivityExecutor executor = new(
            this.options.DataConverter,
            this.loggerFactory,
            this.exceptionPropertiesProvider);

        return await executor.ExecuteAsync(request, activity);
    }

    /// <inheritdoc/>
    public async Task<EntityBatchResult> ExecuteEntityBatchAsync(
        EntityBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        Check.NotNull(request);

        TaskName name = new(request.InstanceId.Name);

        try
        {
            await using AsyncServiceScope scope = this.services.CreateAsyncScope();
            if (this.factory.TryCreateEntity(name, scope.ServiceProvider, out ITaskEntity? entity)
                && entity is not null)
            {
                TaskEntityExecutor executor = new(
                    this.options.DataConverter,
                    this.loggerFactory,
                    this.exceptionPropertiesProvider);
                return await executor.ExecuteBatchAsync(request, entity);
            }

            TaskFailureDetails notFound = new(
                ErrorType: "EntityTaskNotFound",
                ErrorMessage: $"No entity task named '{name}' was found.",
                StackTrace: null,
                InnerFailure: null,
                Properties: null,
                IsNonRetriable: true);

            List<EntityOperationResult> results = Enumerable
                .Repeat(new EntityOperationResult(FailureDetails: notFound), request.Operations.Count)
                .ToList();

            return new EntityBatchResult(
                EntityState: request.EntityState,
                Results: results,
                Actions: [],
                FailureDetails: null);
        }
        catch (Exception ex)
        {
            return new EntityBatchResult(
                EntityState: request.EntityState,
                Results: [],
                Actions: [],
                FailureDetails: TaskFailureDetails.FromException(
                    ex,
                    this.exceptionPropertiesProvider?.GetExceptionProperties(ex)));
        }
    }
}
