// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Native .NET executor for <see cref="ITaskActivity"/> implementations.
/// </summary>
public sealed class TaskActivityExecutor
{
    readonly DataConverter dataConverter;
    readonly ILogger logger;
    readonly IExceptionPropertiesProvider? exceptionPropertiesProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskActivityExecutor"/> class.
    /// </summary>
    /// <param name="dataConverter">Optional data converter.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    public TaskActivityExecutor(
        DataConverter? dataConverter = null,
        ILoggerFactory? loggerFactory = null,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
    {
        this.dataConverter = dataConverter ?? Converters.JsonDataConverter.Default;
        this.logger = Logs.CreateWorkerLogger(loggerFactory ?? NullLoggerFactory.Instance, "Activities");
        this.exceptionPropertiesProvider = exceptionPropertiesProvider;
    }

    /// <summary>
    /// Executes an <see cref="ITaskActivity"/> for the supplied <see cref="ActivityExecutionRequest"/>.
    /// </summary>
    /// <param name="request">The activity execution request.</param>
    /// <param name="activity">The activity implementation.</param>
    /// <returns>The <see cref="ActivityExecutionResult"/>.</returns>
    public async Task<ActivityExecutionResult> ExecuteAsync(
        ActivityExecutionRequest request,
        ITaskActivity activity)
    {
        Check.NotNull(request);
        Check.NotNull(activity);

        TaskName taskName = new(request.Name);
        string instanceId = request.OrchestrationInstance.InstanceId;
        this.logger.ActivityStarted(instanceId, taskName);

        try
        {
            object? deserializedInput = this.dataConverter.Deserialize(request.Input, activity.InputType);
            NativeTaskActivityContext context = new(taskName, instanceId, request.Version ?? string.Empty);

            object? output = await activity.RunAsync(context, deserializedInput);
            string? serializedOutput = this.dataConverter.Serialize(output);

            this.logger.ActivityCompleted(instanceId, taskName);
            return new ActivityExecutionResult(Result: serializedOutput);
        }
        catch (Exception ex)
        {
            this.logger.ActivityFailed(ex, instanceId, taskName);
            IDictionary<string, object?>? properties = this.exceptionPropertiesProvider?.GetExceptionProperties(ex);
            TaskFailureDetails failureDetails = TaskFailureDetails.FromException(ex, properties);
            return new ActivityExecutionResult(FailureDetails: failureDetails);
        }
    }

    sealed class NativeTaskActivityContext : TaskActivityContext
    {
        public NativeTaskActivityContext(TaskName name, string instanceId, string version)
        {
            this.Name = name;
            this.InstanceId = instanceId;
            this.Version = version;
        }

        public override TaskName Name { get; }

        public override string InstanceId { get; }

        public override string Version { get; }
    }
}
