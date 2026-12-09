// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Converters;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Testing;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Entities;
using Microsoft.DurableTask.Worker.Execution;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Grpc.Tests;

/// <summary>
/// Native, Core-free gRPC <see cref="P.TaskHubSidecarService.TaskHubSidecarServiceBase"/> implementation
/// backed by <see cref="InMemoryDurableTaskBackend"/> for end-to-end gRPC integration tests.
/// </summary>
sealed class NativeTaskHubGrpcServer : P.TaskHubSidecarService.TaskHubSidecarServiceBase
{
    readonly InMemoryDurableTaskBackend backend;

    public NativeTaskHubGrpcServer(InMemoryDurableTaskBackend backend)
    {
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public override Task<Empty> Hello(Empty request, ServerCallContext context)
        => Task.FromResult(new Empty());

    public override Task<P.CreateInstanceResponse> StartInstance(P.CreateInstanceRequest request, ServerCallContext context)
    {
        try
        {
            IReadOnlyCollection<OrchestrationRuntimeStatus>? dedupeStatuses = null;
            if (request.OrchestrationIdReusePolicy is { } policy)
            {
                P.OrchestrationStatus[]? protoDedupe =
                    Client.Grpc.ProtoUtils.ConvertReusePolicyToDedupeStatuses(policy);
                if (protoDedupe is not null)
                {
                    dedupeStatuses = protoDedupe.Select(ToRuntimeStatus).ToList();
                }
            }

            Dictionary<string, string>? tags = request.Tags.Count > 0
                ? new Dictionary<string, string>(request.Tags)
                : null;

            string instanceId = this.backend.CreateOrchestration(
                request.Name,
                request.Version,
                string.IsNullOrEmpty(request.InstanceId) ? Guid.NewGuid().ToString("N") : request.InstanceId,
                request.Input,
                tags,
                request.ScheduledStartTimestamp?.ToDateTimeOffset(),
                dedupeStatuses,
                parentInstance: null,
                parentTraceContext: request.ParentTraceContext is { } ptc
                    ? new TraceContext(ptc.TraceParent, ptc.TraceState)
                    : null);

            return Task.FromResult(new P.CreateInstanceResponse { InstanceId = instanceId });
        }
        catch (OrchestrationAlreadyExistsException ex)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, ex.Message));
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }
    }

    public override Task<P.GetInstanceResponse> GetInstance(P.GetInstanceRequest request, ServerCallContext context)
    {
        OrchestrationMetadata? metadata = this.backend.GetInstance(
            request.InstanceId,
            request.GetInputsAndOutputs,
            JsonDataConverter.Default);

        if (metadata is null)
        {
            return Task.FromResult(new P.GetInstanceResponse { Exists = false });
        }

        return Task.FromResult(new P.GetInstanceResponse
        {
            Exists = true,
            OrchestrationState = ToProtoState(metadata),
        });
    }

    public override async Task<P.GetInstanceResponse> WaitForInstanceStart(P.GetInstanceRequest request, ServerCallContext context)
    {
        OrchestrationMetadata metadata = await this.backend.WaitForInstanceStartAsync(
            request.InstanceId,
            request.GetInputsAndOutputs,
            JsonDataConverter.Default,
            context.CancellationToken);

        return new P.GetInstanceResponse
        {
            Exists = true,
            OrchestrationState = ToProtoState(metadata),
        };
    }

    public override async Task<P.GetInstanceResponse> WaitForInstanceCompletion(P.GetInstanceRequest request, ServerCallContext context)
    {
        OrchestrationMetadata metadata = await this.backend.WaitForInstanceCompletionAsync(
            request.InstanceId,
            request.GetInputsAndOutputs,
            JsonDataConverter.Default,
            context.CancellationToken);

        return new P.GetInstanceResponse
        {
            Exists = true,
            OrchestrationState = ToProtoState(metadata),
        };
    }

    public override Task<P.RaiseEventResponse> RaiseEvent(P.RaiseEventRequest request, ServerCallContext context)
    {
        this.backend.RaiseEvent(request.InstanceId, request.Name, request.Input);
        return Task.FromResult(new P.RaiseEventResponse());
    }

    public override Task<P.TerminateResponse> TerminateInstance(P.TerminateRequest request, ServerCallContext context)
    {
        this.backend.TerminateInstance(request.InstanceId, request.Output, request.Recursive);
        return Task.FromResult(new P.TerminateResponse());
    }

    public override Task<P.SuspendResponse> SuspendInstance(P.SuspendRequest request, ServerCallContext context)
    {
        this.backend.SuspendInstance(request.InstanceId, request.Reason);
        return Task.FromResult(new P.SuspendResponse());
    }

    public override Task<P.ResumeResponse> ResumeInstance(P.ResumeRequest request, ServerCallContext context)
    {
        this.backend.ResumeInstance(request.InstanceId, request.Reason);
        return Task.FromResult(new P.ResumeResponse());
    }

    public override Task<P.RestartInstanceResponse> RestartInstance(P.RestartInstanceRequest request, ServerCallContext context)
    {
        try
        {
            string id = this.backend.RestartInstance(request.InstanceId, request.RestartWithNewInstanceId);
            return Task.FromResult(new P.RestartInstanceResponse { InstanceId = id });
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
    }

    public override Task<P.QueryInstancesResponse> QueryInstances(P.QueryInstancesRequest request, ServerCallContext context)
    {
        OrchestrationQuery filter = new()
        {
            CreatedFrom = request.Query.CreatedTimeFrom?.ToDateTimeOffset(),
            CreatedTo = request.Query.CreatedTimeTo?.ToDateTimeOffset(),
            FetchInputsAndOutputs = request.Query.FetchInputsAndOutputs,
            InstanceIdPrefix = request.Query.InstanceIdPrefix,
            PageSize = request.Query.MaxInstanceCount,
            Statuses = request.Query.RuntimeStatus.Count > 0
                ? request.Query.RuntimeStatus.Select(ToRuntimeStatus).ToList()
                : null,
        };

        IReadOnlyList<OrchestrationMetadata> matches = this.backend.QueryInstances(filter, JsonDataConverter.Default)
            .OrderBy(m => m.InstanceId, StringComparer.Ordinal)
            .ToList();

        int startIndex = 0;
        if (!string.IsNullOrEmpty(request.Query.ContinuationToken)
            && int.TryParse(request.Query.ContinuationToken, out int parsedOffset)
            && parsedOffset >= 0)
        {
            startIndex = parsedOffset;
        }

        int pageSize = request.Query.MaxInstanceCount > 0 ? request.Query.MaxInstanceCount : matches.Count;
        P.QueryInstancesResponse response = new();
        int endIndex = Math.Min(startIndex + pageSize, matches.Count);
        for (int i = startIndex; i < endIndex; i++)
        {
            response.OrchestrationState.Add(ToProtoState(matches[i]));
        }

        if (endIndex < matches.Count)
        {
            response.ContinuationToken = endIndex.ToString();
        }

        return Task.FromResult(response);
    }

    public override Task<P.PurgeInstancesResponse> PurgeInstances(P.PurgeInstancesRequest request, ServerCallContext context)
    {
        PurgeResult result = request.RequestCase switch
        {
            P.PurgeInstancesRequest.RequestOneofCase.InstanceId =>
                this.backend.PurgeInstance(request.InstanceId, request.Recursive),
            P.PurgeInstancesRequest.RequestOneofCase.PurgeInstanceFilter =>
                this.backend.PurgeAllInstances(
                    new PurgeInstancesFilter(
                        CreatedFrom: request.PurgeInstanceFilter.CreatedTimeFrom?.ToDateTimeOffset(),
                        CreatedTo: request.PurgeInstanceFilter.CreatedTimeTo?.ToDateTimeOffset(),
                        Statuses: request.PurgeInstanceFilter.RuntimeStatus.Count > 0
                            ? request.PurgeInstanceFilter.RuntimeStatus.Select(ToRuntimeStatus).ToList()
                            : null),
                    request.Recursive),
            _ => new PurgeResult(0),
        };

        return Task.FromResult(new P.PurgeInstancesResponse
        {
            DeletedInstanceCount = result.PurgedInstanceCount,
            IsComplete = result.IsComplete,
        });
    }

    public override async Task StreamInstanceHistory(
        P.StreamInstanceHistoryRequest request,
        IServerStreamWriter<P.HistoryChunk> responseStream,
        ServerCallContext context)
    {
        IReadOnlyList<HistoryEvent> events;
        try
        {
            events = this.backend.GetHistory(request.InstanceId);
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.NotFound, ex.Message));
        }

        P.HistoryChunk chunk = new();
        foreach (HistoryEvent ev in events)
        {
            chunk.Events.Add(ToProtoHistoryEvent(ev));
        }

        await responseStream.WriteAsync(chunk, context.CancellationToken);
    }

    public override async Task GetWorkItems(
        P.GetWorkItemsRequest request,
        IServerStreamWriter<P.WorkItem> responseStream,
        ServerCallContext context)
    {
        await foreach (InMemoryWorkItem workItem in this.backend.ReadWorkItemsAsync(context.CancellationToken))
        {
            P.WorkItem proto = new() { CompletionToken = workItem.CompletionToken };

            if (workItem.OrchestrationRequest is { } orchReq)
            {
                P.OrchestratorRequest protoOrch = new()
                {
                    InstanceId = orchReq.InstanceId,
                    ExecutionId = orchReq.ExecutionId,
                    OrchestrationTraceContext = !string.IsNullOrEmpty(workItem.OrchestrationSpanId)
                        ? new P.OrchestrationTraceContext
                        {
                            SpanID = workItem.OrchestrationSpanId,
                            SpanStartTime = workItem.OrchestrationSpanStartTime.HasValue
                                ? Timestamp.FromDateTimeOffset(workItem.OrchestrationSpanStartTime.Value)
                                : null,
                        }
                        : null,
                };
                foreach (HistoryEvent past in orchReq.PastEvents)
                {
                    protoOrch.PastEvents.Add(ToProtoHistoryEvent(past));
                }

                foreach (HistoryEvent next in orchReq.NewEvents)
                {
                    protoOrch.NewEvents.Add(ToProtoHistoryEvent(next));
                }

                proto.OrchestratorRequest = protoOrch;
            }
            else if (workItem.ActivityRequest is { } actReq)
            {
                P.ActivityRequest protoAct = new()
                {
                    Name = actReq.Name,
                    Version = actReq.Version,
                    Input = actReq.Input,
                    TaskId = actReq.TaskId,
                    ParentTraceContext = actReq.ParentTraceContext is { } atc
                        ? new P.TraceContext { TraceParent = atc.TraceParent, TraceState = atc.TraceState }
                        : null,
                    OrchestrationInstance = new P.OrchestrationInstance
                    {
                        InstanceId = actReq.OrchestrationInstance.InstanceId,
                        ExecutionId = actReq.OrchestrationInstance.ExecutionId,
                    },
                };
                if (actReq.Tags is not null)
                {
                    foreach (KeyValuePair<string, string> tag in actReq.Tags)
                    {
                        protoAct.Tags[tag.Key] = tag.Value;
                    }
                }

                proto.ActivityRequest = protoAct;
            }
            else if (workItem.EntityBatchRequest is { } entityReq)
            {
                P.EntityRequest protoEntity = new()
                {
                    InstanceId = entityReq.InstanceId.ToString(),
                    EntityState = entityReq.EntityState,
                };
                foreach (EntityOperationRequest op in entityReq.Operations)
                {
                    protoEntity.OperationRequests.Add(new P.HistoryEvent
                    {
                        EventId = -1,
                        Timestamp = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
                        EntityOperationSignaled = new P.EntityOperationSignaledEvent
                        {
                            RequestId = op.RequestId,
                            Operation = op.Operation,
                            Input = op.Input,
                            TargetInstanceId = entityReq.InstanceId.ToString(),
                        },
                    });
                }

                proto.EntityRequestV2 = protoEntity;
            }

            await responseStream.WriteAsync(proto, context.CancellationToken);
        }
    }

    public override Task<P.CompleteTaskResponse> CompleteOrchestratorTask(P.OrchestratorResponse response, ServerCallContext context)
    {
        List<OrchestratorAction> actions = new(response.Actions.Count);
        foreach (P.OrchestratorAction a in response.Actions)
        {
            actions.Add(FromProtoAction(a));
        }

        this.backend.CompleteOrchestrationWorkItem(
            response.CompletionToken,
            new OrchestrationExecutionResult(actions, response.CustomStatus),
            response.OrchestrationTraceContext?.SpanID,
            response.OrchestrationTraceContext?.SpanStartTime?.ToDateTimeOffset());

        return Task.FromResult(new P.CompleteTaskResponse());
    }

    public override Task<P.CompleteTaskResponse> CompleteActivityTask(P.ActivityResponse response, ServerCallContext context)
    {
        this.backend.CompleteActivityWorkItem(
            response.CompletionToken,
            new ActivityExecutionResult(response.Result, FromProtoFailure(response.FailureDetails)));

        return Task.FromResult(new P.CompleteTaskResponse());
    }

    public override Task<P.CompleteTaskResponse> CompleteEntityTask(P.EntityBatchResult response, ServerCallContext context)
    {
        List<EntityOperationResult> results = response.Results.Select(r =>
            r.ResultTypeCase == P.OperationResult.ResultTypeOneofCase.Failure
                ? new EntityOperationResult(FailureDetails: FromProtoFailure(r.Failure.FailureDetails))
                : new EntityOperationResult(Result: r.Success?.Result)).ToList();

        List<EntityOperationAction> actions = [];
        foreach (P.OperationAction a in response.Actions)
        {
            if (a.SendSignal is { } sig)
            {
                actions.Add(new SendSignalEntityAction(sig.InstanceId, sig.Name, sig.Input, sig.ScheduledTime?.ToDateTimeOffset()));
            }
            else if (a.StartNewOrchestration is { } start)
            {
                actions.Add(new StartNewOrchestrationEntityAction(
                    start.InstanceId,
                    start.Name,
                    start.Version,
                    start.Input,
                    start.Tags.Count > 0 ? new Dictionary<string, string>(start.Tags) : null,
                    start.ScheduledTime?.ToDateTimeOffset()));
            }
        }

        this.backend.CompleteEntityWorkItem(
            response.CompletionToken,
            new EntityBatchResult(response.EntityState, results, actions, FromProtoFailure(response.FailureDetails)));

        return Task.FromResult(new P.CompleteTaskResponse());
    }

    public override Task<P.AbandonOrchestrationTaskResponse> AbandonTaskOrchestratorWorkItem(
        P.AbandonOrchestrationTaskRequest request, ServerCallContext context)
    {
        this.backend.AbandonWorkItem(request.CompletionToken);
        return Task.FromResult(new P.AbandonOrchestrationTaskResponse());
    }

    public override Task<P.AbandonActivityTaskResponse> AbandonTaskActivityWorkItem(
        P.AbandonActivityTaskRequest request, ServerCallContext context)
    {
        this.backend.AbandonWorkItem(request.CompletionToken);
        return Task.FromResult(new P.AbandonActivityTaskResponse());
    }

    public override Task<P.AbandonEntityTaskResponse> AbandonTaskEntityWorkItem(
        P.AbandonEntityTaskRequest request, ServerCallContext context)
    {
        this.backend.AbandonWorkItem(request.CompletionToken);
        return Task.FromResult(new P.AbandonEntityTaskResponse());
    }

    static OrchestrationRuntimeStatus ToRuntimeStatus(P.OrchestrationStatus status) => status switch
    {
        P.OrchestrationStatus.Running => OrchestrationRuntimeStatus.Running,
        P.OrchestrationStatus.Completed => OrchestrationRuntimeStatus.Completed,
#pragma warning disable CS0618
        P.OrchestrationStatus.ContinuedAsNew => OrchestrationRuntimeStatus.ContinuedAsNew,
#pragma warning restore CS0618
        P.OrchestrationStatus.Failed => OrchestrationRuntimeStatus.Failed,
        P.OrchestrationStatus.Terminated => OrchestrationRuntimeStatus.Terminated,
        P.OrchestrationStatus.Pending => OrchestrationRuntimeStatus.Pending,
        P.OrchestrationStatus.Suspended => OrchestrationRuntimeStatus.Suspended,
        P.OrchestrationStatus.Canceled => OrchestrationRuntimeStatus.Terminated,
        _ => (OrchestrationRuntimeStatus)(int)status,
    };

    static P.OrchestrationStatus ToProtoStatus(OrchestrationRuntimeStatus status) => status switch
    {
        OrchestrationRuntimeStatus.Running => P.OrchestrationStatus.Running,
        OrchestrationRuntimeStatus.Completed => P.OrchestrationStatus.Completed,
#pragma warning disable CS0618
        OrchestrationRuntimeStatus.ContinuedAsNew => P.OrchestrationStatus.ContinuedAsNew,
#pragma warning restore CS0618
        OrchestrationRuntimeStatus.Failed => P.OrchestrationStatus.Failed,
        OrchestrationRuntimeStatus.Terminated => P.OrchestrationStatus.Terminated,
        OrchestrationRuntimeStatus.Pending => P.OrchestrationStatus.Pending,
        OrchestrationRuntimeStatus.Suspended => P.OrchestrationStatus.Suspended,
        _ => (P.OrchestrationStatus)(int)status,
    };

    static P.OrchestrationState ToProtoState(OrchestrationMetadata metadata)
    {
        P.OrchestrationState state = new()
        {
            InstanceId = metadata.InstanceId,
            Name = metadata.Name,
            OrchestrationStatus = ToProtoStatus(metadata.RuntimeStatus),
            CreatedTimestamp = Timestamp.FromDateTimeOffset(metadata.CreatedAt),
            LastUpdatedTimestamp = Timestamp.FromDateTimeOffset(metadata.LastUpdatedAt),
            Input = metadata.SerializedInput,
            Output = metadata.SerializedOutput,
            CustomStatus = metadata.SerializedCustomStatus,
            FailureDetails = ToProtoFailure(metadata.FailureDetails),
        };
        if (metadata.Tags is not null)
        {
            foreach (KeyValuePair<string, string> tag in metadata.Tags)
            {
                state.Tags[tag.Key] = tag.Value;
            }
        }

        return state;
    }

    static P.TaskFailureDetails? ToProtoFailure(TaskFailureDetails? details)
    {
        if (details is null)
        {
            return null;
        }

        P.TaskFailureDetails proto = new()
        {
            ErrorType = details.ErrorType,
            ErrorMessage = details.ErrorMessage,
            StackTrace = details.StackTrace,
            IsNonRetriable = details.IsNonRetriable,
            InnerFailure = ToProtoFailure(details.InnerFailure),
        };
        if (details.Properties is not null)
        {
            foreach (KeyValuePair<string, object?> kvp in details.Properties)
            {
                proto.Properties[kvp.Key] = ToProtoValue(kvp.Value);
            }
        }

        return proto;
    }

    static TaskFailureDetails? FromProtoFailure(P.TaskFailureDetails? proto)
    {
        if (proto is null)
        {
            return null;
        }

        Dictionary<string, object?>? props = proto.Properties.Count > 0
            ? proto.Properties.ToDictionary(kvp => kvp.Key, kvp => FromProtoValue(kvp.Value))
            : null;

        return new TaskFailureDetails(
            proto.ErrorType,
            proto.ErrorMessage,
            proto.StackTrace,
            FromProtoFailure(proto.InnerFailure),
            props,
            proto.IsNonRetriable);
    }

    static Value ToProtoValue(object? obj) => obj switch
    {
        null => Value.ForNull(),
        string s => Value.ForString(s),
        bool b => Value.ForBool(b),
        int i => Value.ForNumber(i),
        long l => Value.ForNumber(l),
        float f => Value.ForNumber(f),
        double d => Value.ForNumber(d),
        decimal dec => Value.ForNumber((double)dec),
        DateTime dt => Value.ForString($"dt:{dt:O}"),
        DateTimeOffset dto => Value.ForString($"dto:{dto:O}"),
        IDictionary<string, object?> dict => Value.ForStruct(new Struct
        {
            Fields = { dict.ToDictionary(kvp => kvp.Key, kvp => ToProtoValue(kvp.Value)) },
        }),
        System.Collections.IEnumerable e => Value.ForList(e.Cast<object?>().Select(ToProtoValue).ToArray()),
        _ => Value.ForString(obj.ToString() ?? string.Empty),
    };

    static object? FromProtoValue(Value value) => value.KindCase switch
    {
        Value.KindOneofCase.NullValue => null,
        Value.KindOneofCase.NumberValue => value.NumberValue,
        Value.KindOneofCase.BoolValue => value.BoolValue,
        Value.KindOneofCase.StringValue => value.StringValue,
        Value.KindOneofCase.StructValue => value.StructValue.Fields.ToDictionary(kvp => kvp.Key, kvp => FromProtoValue(kvp.Value)),
        Value.KindOneofCase.ListValue => value.ListValue.Values.Select(FromProtoValue).ToList(),
        _ => null,
    };

    static OrchestratorAction FromProtoAction(P.OrchestratorAction a)
    {
        return a.OrchestratorActionTypeCase switch
        {
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.ScheduleTask => new ScheduleTaskAction(
                a.Id,
                a.ScheduleTask.Name,
                a.ScheduleTask.Version,
                a.ScheduleTask.Input,
                a.ScheduleTask.Tags.Count > 0 ? new Dictionary<string, string>(a.ScheduleTask.Tags) : null,
                a.ScheduleTask.ParentTraceContext is { } stc ? new TraceContext(stc.TraceParent, stc.TraceState) : null),
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.CreateSubOrchestration => new CreateSubOrchestrationAction(
                a.Id,
                a.CreateSubOrchestration.InstanceId,
                a.CreateSubOrchestration.Name,
                a.CreateSubOrchestration.Version,
                a.CreateSubOrchestration.Input,
                a.CreateSubOrchestration.Tags.Count > 0 ? new Dictionary<string, string>(a.CreateSubOrchestration.Tags) : null,
                a.CreateSubOrchestration.ParentTraceContext is { } sotc ? new TraceContext(sotc.TraceParent, sotc.TraceState) : null),
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.CreateTimer => new CreateTimerAction(
                a.Id,
                a.CreateTimer.FireAt.ToDateTimeOffset()),
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.SendEvent => new SendEventAction(
                a.Id,
                new OrchestrationInstance(a.SendEvent.Instance.InstanceId, a.SendEvent.Instance.ExecutionId),
                a.SendEvent.Name,
                a.SendEvent.Data),
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.CompleteOrchestration => new CompleteOrchestrationAction(
                a.Id,
                ToRuntimeStatus(a.CompleteOrchestration.OrchestrationStatus),
                a.CompleteOrchestration.Result,
                FromProtoFailure(a.CompleteOrchestration.FailureDetails),
                a.CompleteOrchestration.NewVersion,
                a.CompleteOrchestration.CarryoverEvents.Count > 0
                    ? a.CompleteOrchestration.CarryoverEvents.Select(FromProtoCarryoverEvent).ToList()
                    : null,
                a.CompleteOrchestration.Tags.Count > 0 ? new Dictionary<string, string>(a.CompleteOrchestration.Tags) : null),
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.TerminateOrchestration => new TerminateOrchestrationAction(
                a.Id,
                a.TerminateOrchestration.InstanceId,
                a.TerminateOrchestration.Reason,
                a.TerminateOrchestration.Recurse),
            P.OrchestratorAction.OrchestratorActionTypeOneofCase.SendEntityMessage => FromProtoEntityMessage(a.Id, a.SendEntityMessage),
            _ => throw new NotSupportedException($"Unsupported action '{a.OrchestratorActionTypeCase}'."),
        };
    }

    static OrchestratorAction FromProtoEntityMessage(int id, P.SendEntityMessageAction msg) => msg.EntityMessageTypeCase switch
    {
        P.SendEntityMessageAction.EntityMessageTypeOneofCase.EntityOperationSignaled => new SendEntityOperationSignalAction(
            id,
            EntityInstanceId.FromString(msg.EntityOperationSignaled.TargetInstanceId),
            msg.EntityOperationSignaled.Operation,
            msg.EntityOperationSignaled.RequestId,
            msg.EntityOperationSignaled.Input,
            msg.EntityOperationSignaled.ScheduledTime?.ToDateTimeOffset()),
        P.SendEntityMessageAction.EntityMessageTypeOneofCase.EntityOperationCalled => new SendEntityOperationCallAction(
            id,
            EntityInstanceId.FromString(msg.EntityOperationCalled.TargetInstanceId),
            msg.EntityOperationCalled.Operation,
            msg.EntityOperationCalled.RequestId,
            msg.EntityOperationCalled.ParentInstanceId,
            msg.EntityOperationCalled.ParentExecutionId,
            msg.EntityOperationCalled.Input,
            msg.EntityOperationCalled.ScheduledTime?.ToDateTimeOffset()),
        P.SendEntityMessageAction.EntityMessageTypeOneofCase.EntityLockRequested => new SendEntityLockRequestAction(
            id,
            msg.EntityLockRequested.CriticalSectionId,
            msg.EntityLockRequested.LockSet.Select(EntityInstanceId.FromString).ToList(),
            msg.EntityLockRequested.Position,
            msg.EntityLockRequested.ParentInstanceId),
        P.SendEntityMessageAction.EntityMessageTypeOneofCase.EntityUnlockSent => new SendEntityUnlockAction(
            id,
            msg.EntityUnlockSent.CriticalSectionId,
            EntityInstanceId.FromString(msg.EntityUnlockSent.TargetInstanceId),
            msg.EntityUnlockSent.ParentInstanceId),
        _ => throw new NotSupportedException($"Unsupported entity message '{msg.EntityMessageTypeCase}'."),
    };

    static HistoryEvent FromProtoCarryoverEvent(P.HistoryEvent ev) => new EventRaisedEvent(
        ev.EventId,
        ev.Timestamp?.ToDateTimeOffset() ?? DateTimeOffset.UtcNow,
        ev.EventRaised.Name,
        ev.EventRaised.Input);

    static P.HistoryEvent ToProtoHistoryEvent(HistoryEvent ev)
    {
        P.HistoryEvent proto = new()
        {
            EventId = ev.EventId,
            Timestamp = Timestamp.FromDateTimeOffset(ev.Timestamp),
        };

        switch (ev)
        {
            case ExecutionStartedEvent s:
                P.ExecutionStartedEvent ps = new()
                {
                    Name = s.Name,
                    Version = s.Version,
                    Input = s.Input,
                    OrchestrationInstance = s.OrchestrationInstance is { } oi
                        ? new P.OrchestrationInstance { InstanceId = oi.InstanceId, ExecutionId = oi.ExecutionId }
                        : null,
                    ParentInstance = s.ParentInstance is { } pi
                        ? new P.ParentInstanceInfo
                        {
                            TaskScheduledId = pi.TaskScheduledId,
                            Name = pi.Name,
                            Version = pi.Version,
                            OrchestrationInstance = pi.OrchestrationInstance is { } poi
                                ? new P.OrchestrationInstance { InstanceId = poi.InstanceId, ExecutionId = poi.ExecutionId }
                                : null,
                        }
                        : null,
                    ScheduledStartTimestamp = s.ScheduledStartTimestamp.HasValue ? Timestamp.FromDateTimeOffset(s.ScheduledStartTimestamp.Value) : null,
                    ParentTraceContext = s.ParentTraceContext is { } ptc
                        ? new P.TraceContext { TraceParent = ptc.TraceParent, TraceState = ptc.TraceState }
                        : null,
                };
                if (s.Tags is not null)
                {
                    foreach (KeyValuePair<string, string> tag in s.Tags)
                    {
                        ps.Tags[tag.Key] = tag.Value;
                    }
                }

                proto.ExecutionStarted = ps;
                break;
            case ExecutionCompletedEvent c:
                proto.ExecutionCompleted = new P.ExecutionCompletedEvent
                {
                    OrchestrationStatus = ToProtoStatus(c.OrchestrationStatus),
                    Result = c.Result,
                    FailureDetails = ToProtoFailure(c.FailureDetails),
                };
                break;
            case ExecutionTerminatedEvent t:
                proto.ExecutionTerminated = new P.ExecutionTerminatedEvent { Input = t.Input, Recurse = t.Recurse };
                break;
            case ExecutionSuspendedEvent sus:
                proto.ExecutionSuspended = new P.ExecutionSuspendedEvent { Input = sus.Input };
                break;
            case ExecutionResumedEvent res:
                proto.ExecutionResumed = new P.ExecutionResumedEvent { Input = res.Input };
                break;
            case OrchestratorStartedEvent:
                proto.OrchestratorStarted = new P.OrchestratorStartedEvent();
                break;
            case OrchestratorCompletedEvent:
                proto.OrchestratorCompleted = new P.OrchestratorCompletedEvent();
                break;
            case TaskScheduledEvent ts:
                P.TaskScheduledEvent pts = new()
                {
                    Name = ts.Name,
                    Version = ts.Version,
                    Input = ts.Input,
                    ParentTraceContext = ts.ParentTraceContext is { } ttc
                        ? new P.TraceContext { TraceParent = ttc.TraceParent, TraceState = ttc.TraceState }
                        : null,
                };
                if (ts.Tags is not null)
                {
                    foreach (KeyValuePair<string, string> tag in ts.Tags)
                    {
                        pts.Tags[tag.Key] = tag.Value;
                    }
                }

                proto.TaskScheduled = pts;
                break;
            case TaskCompletedEvent tc:
                proto.TaskCompleted = new P.TaskCompletedEvent { TaskScheduledId = tc.TaskScheduledId, Result = tc.Result };
                break;
            case TaskFailedEvent tf:
                proto.TaskFailed = new P.TaskFailedEvent { TaskScheduledId = tf.TaskScheduledId, FailureDetails = ToProtoFailure(tf.FailureDetails) };
                break;
            case SubOrchestrationInstanceCreatedEvent sc:
                P.SubOrchestrationInstanceCreatedEvent psc = new()
                {
                    InstanceId = sc.InstanceId,
                    Name = sc.Name,
                    Version = sc.Version,
                    Input = sc.Input,
                    ParentTraceContext = sc.ParentTraceContext is { } sct
                        ? new P.TraceContext { TraceParent = sct.TraceParent, TraceState = sct.TraceState }
                        : null,
                };
                if (sc.Tags is not null)
                {
                    foreach (KeyValuePair<string, string> tag in sc.Tags)
                    {
                        psc.Tags[tag.Key] = tag.Value;
                    }
                }

                proto.SubOrchestrationInstanceCreated = psc;
                break;
            case SubOrchestrationInstanceCompletedEvent scc:
                proto.SubOrchestrationInstanceCompleted = new P.SubOrchestrationInstanceCompletedEvent
                {
                    TaskScheduledId = scc.TaskScheduledId,
                    Result = scc.Result,
                };
                break;
            case SubOrchestrationInstanceFailedEvent scf:
                proto.SubOrchestrationInstanceFailed = new P.SubOrchestrationInstanceFailedEvent
                {
                    TaskScheduledId = scf.TaskScheduledId,
                    FailureDetails = ToProtoFailure(scf.FailureDetails),
                };
                break;
            case TimerCreatedEvent tcr:
                proto.TimerCreated = new P.TimerCreatedEvent { FireAt = Timestamp.FromDateTimeOffset(tcr.FireAt) };
                break;
            case TimerFiredEvent tfir:
                proto.TimerFired = new P.TimerFiredEvent { FireAt = Timestamp.FromDateTimeOffset(tfir.FireAt), TimerId = tfir.TimerId };
                break;
            case EventSentEvent es:
                proto.EventSent = new P.EventSentEvent { InstanceId = es.InstanceId, Name = es.Name, Input = es.Input };
                break;
            case EventRaisedEvent er:
                proto.EventRaised = new P.EventRaisedEvent { Name = er.Name, Input = er.Input };
                break;
            case ContinueAsNewEvent can:
                proto.ContinueAsNew = new P.ContinueAsNewEvent { Input = can.Input };
                break;
            case EntityOperationSignaledEvent eos:
                proto.EntityOperationSignaled = new P.EntityOperationSignaledEvent
                {
                    RequestId = eos.RequestId,
                    Operation = eos.Operation,
                    Input = eos.Input,
                    TargetInstanceId = eos.TargetInstanceId,
                    ScheduledTime = eos.ScheduledTime.HasValue ? Timestamp.FromDateTimeOffset(eos.ScheduledTime.Value) : null,
                };
                break;
            case EntityOperationCalledEvent eoc:
                proto.EntityOperationCalled = new P.EntityOperationCalledEvent
                {
                    RequestId = eoc.RequestId,
                    Operation = eoc.Operation,
                    Input = eoc.Input,
                    ParentInstanceId = eoc.ParentInstanceId,
                    ParentExecutionId = eoc.ParentExecutionId,
                    TargetInstanceId = eoc.TargetInstanceId,
                    ScheduledTime = eoc.ScheduledTime.HasValue ? Timestamp.FromDateTimeOffset(eoc.ScheduledTime.Value) : null,
                };
                break;
            case EntityOperationCompletedEvent ecomp:
                proto.EntityOperationCompleted = new P.EntityOperationCompletedEvent
                {
                    RequestId = ecomp.RequestId,
                    Output = ecomp.Output,
                };
                break;
            case EntityOperationFailedEvent efail:
                proto.EntityOperationFailed = new P.EntityOperationFailedEvent
                {
                    RequestId = efail.RequestId,
                    FailureDetails = ToProtoFailure(efail.FailureDetails),
                };
                break;
            case EntityLockRequestedEvent elr:
                proto.EntityLockRequested = new P.EntityLockRequestedEvent
                {
                    CriticalSectionId = elr.CriticalSectionId,
                    LockSet = { elr.LockSet },
                    Position = elr.Position,
                    ParentInstanceId = elr.ParentInstanceId,
                };
                break;
            case EntityLockGrantedEvent elg:
                proto.EntityLockGranted = new P.EntityLockGrantedEvent { CriticalSectionId = elg.CriticalSectionId };
                break;
            case EntityUnlockSentEvent eus:
                proto.EntityUnlockSent = new P.EntityUnlockSentEvent
                {
                    CriticalSectionId = eus.CriticalSectionId,
                    ParentInstanceId = eus.ParentInstanceId,
                    TargetInstanceId = eus.TargetInstanceId,
                };
                break;
            default:
                proto.GenericEvent = new P.GenericEvent { Data = ev.EventType.ToString() };
                break;
        }

        return proto;
    }
}
