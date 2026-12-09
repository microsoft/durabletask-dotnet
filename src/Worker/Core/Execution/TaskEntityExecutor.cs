// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Native .NET transactional batch executor for <see cref="ITaskEntity"/> implementations.
/// </summary>
public sealed class TaskEntityExecutor
{
    readonly DataConverter dataConverter;
    readonly ILogger logger;
    readonly IExceptionPropertiesProvider? exceptionPropertiesProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="TaskEntityExecutor"/> class.
    /// </summary>
    /// <param name="dataConverter">Optional data converter.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    public TaskEntityExecutor(
        DataConverter? dataConverter = null,
        ILoggerFactory? loggerFactory = null,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
    {
        this.dataConverter = dataConverter ?? Converters.JsonDataConverter.Default;
        this.logger = Logs.CreateWorkerLogger(loggerFactory ?? NullLoggerFactory.Instance, "Entities");
        this.exceptionPropertiesProvider = exceptionPropertiesProvider;
    }

    /// <summary>
    /// Executes a batch of entity operations transactionally against <paramref name="entity"/>.
    /// </summary>
    /// <param name="batch">The entity batch request.</param>
    /// <param name="entity">The entity implementation.</param>
    /// <returns>The <see cref="EntityBatchResult"/>.</returns>
    public async Task<EntityBatchResult> ExecuteBatchAsync(
        EntityBatchRequest batch,
        ITaskEntity entity)
    {
        Check.NotNull(batch);
        Check.NotNull(entity);

        NativeEntityState state = new(this.dataConverter)
        {
            CurrentState = batch.EntityState,
        };
        state.Commit();

        NativeEntityContext context = new(batch.InstanceId, this.dataConverter);
        NativeEntityOperation operation = new(this.dataConverter, context, state);
        List<EntityOperationResult> results = new(batch.Operations.Count);

        foreach (EntityOperationRequest current in batch.Operations)
        {
            DateTimeOffset startTime = DateTimeOffset.UtcNow;
            operation.SetNameAndInput(current.Operation, current.Input);
            context.ParentTraceContext = current.ParentTraceContext;

            try
            {
                object? result = await entity.RunAsync(operation);
                string? serializedResult = this.dataConverter.Serialize(result);

                results.Add(new EntityOperationResult(
                    Result: serializedResult,
                    FailureDetails: null,
                    StartTimeUtc: startTime,
                    EndTimeUtc: DateTimeOffset.UtcNow));

                state.Commit();
                context.Commit();
            }
            catch (Exception applicationException)
            {
                this.logger.OperationError(applicationException, batch.InstanceId, current.Operation);
                IDictionary<string, object?>? properties = this.exceptionPropertiesProvider?.GetExceptionProperties(applicationException);
                results.Add(new EntityOperationResult(
                    Result: null,
                    FailureDetails: TaskFailureDetails.FromException(applicationException, properties),
                    StartTimeUtc: startTime,
                    EndTimeUtc: DateTimeOffset.UtcNow));

                state.Rollback();
                context.Rollback();
            }
        }

        return new EntityBatchResult(
            EntityState: state.CurrentState,
            Results: results,
            Actions: [.. context.Actions],
            FailureDetails: null);
    }

    sealed class NativeEntityState : TaskEntityState
    {
        readonly DataConverter dataConverter;
        string? value;
        object? cachedValue;
        string? checkpointValue;

        public NativeEntityState(DataConverter dataConverter)
        {
            this.dataConverter = dataConverter;
        }

        public override bool HasState => this.value is not null;

        public string? CurrentState
        {
            get => this.value;
            set
            {
                if (this.value != value)
                {
                    this.value = value;
                    this.cachedValue = null;
                }
            }
        }

        public void Commit() => this.checkpointValue = this.value;

        public void Rollback()
        {
            this.CurrentState = this.checkpointValue;
            this.cachedValue = null;
        }

        public override object? GetState(Type type)
        {
            if (this.cachedValue?.GetType() is Type t && type.IsAssignableFrom(t))
            {
                return this.cachedValue;
            }

            this.cachedValue = this.dataConverter.Deserialize(this.value, type);
            return this.cachedValue;
        }

        public override void SetState(object? state)
        {
            this.value = this.dataConverter.Serialize(state);
            this.cachedValue = state;
        }
    }

    sealed class NativeEntityContext : TaskEntityContext
    {
        readonly DataConverter dataConverter;
        readonly List<EntityOperationAction> actions = [];
        int checkpointPosition;

        public NativeEntityContext(EntityInstanceId id, DataConverter dataConverter)
        {
            this.Id = id;
            this.dataConverter = dataConverter;
        }

        public override EntityInstanceId Id { get; }

        public IReadOnlyList<EntityOperationAction> Actions => this.actions;

        public TraceContext? ParentTraceContext { get; set; }

        public void Commit() => this.checkpointPosition = this.actions.Count;

        public void Rollback()
        {
            if (this.actions.Count > this.checkpointPosition)
            {
                this.actions.RemoveRange(this.checkpointPosition, this.actions.Count - this.checkpointPosition);
            }
        }

        public override void SignalEntity(EntityInstanceId id, string operationName, object? input = null, SignalEntityOptions? options = null)
        {
            Check.NotDefault(id);

            this.actions.Add(new SendSignalEntityAction(
                InstanceId: id.ToString(),
                Name: operationName,
                Input: this.dataConverter.Serialize(input),
                ScheduledTime: options?.SignalTime?.ToUniversalTime(),
                RequestTime: DateTimeOffset.UtcNow,
                ParentTraceContext: this.ParentTraceContext));
        }

        public override string ScheduleNewOrchestration(TaskName name, object? input = null, StartOrchestrationOptions? options = null)
        {
            Check.NotEntity(options?.InstanceId);

            string instanceId = options?.InstanceId ?? Guid.NewGuid().ToString("N");
            Dictionary<string, string>? tags = options?.Tags?.ToDictionary(
                static tag => tag.Key,
                static tag => Check.NotNull(tag.Value));

            this.actions.Add(new StartNewOrchestrationEntityAction(
                InstanceId: instanceId,
                Name: name.Name,
                Version: options?.Version ?? string.Empty,
                Input: this.dataConverter.Serialize(input),
                Tags: tags,
                ScheduledStartTime: options?.StartAt?.ToUniversalTime(),
                RequestTime: DateTimeOffset.UtcNow,
                ParentTraceContext: this.ParentTraceContext));

            return instanceId;
        }
    }

    sealed class NativeEntityOperation : TaskEntityOperation
    {
        readonly DataConverter dataConverter;
        string? name;
        string? input;

        public NativeEntityOperation(DataConverter dataConverter, TaskEntityContext context, TaskEntityState state)
        {
            this.dataConverter = dataConverter;
            this.Context = context;
            this.State = state;
        }

        public override string Name => this.name!;

        public override TaskEntityContext Context { get; }

        public override TaskEntityState State { get; }

        public override bool HasInput => this.input is not null;

        public override object? GetInput(Type inputType)
        {
            return this.dataConverter.Deserialize(this.input, inputType);
        }

        public void SetNameAndInput(string name, string? input)
        {
            this.name = name;
            this.input = input;
        }
    }
}
