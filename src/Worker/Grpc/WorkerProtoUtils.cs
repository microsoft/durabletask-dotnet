// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Tracing;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Entities;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Worker.Grpc;

/// <summary>
/// Protobuf conversion utilities specific to the gRPC worker.
/// </summary>
static class WorkerProtoUtils
{
    /// <summary>
    /// Constructs a protobuf <see cref="P.OrchestratorResponse"/> from native <see cref="OrchestratorAction"/> instances.
    /// </summary>
    /// <param name="instanceId">The orchestrator instance ID.</param>
    /// <param name="executionId">The orchestrator execution ID.</param>
    /// <param name="customStatus">The optional serialized custom status.</param>
    /// <param name="actions">The native orchestrator actions.</param>
    /// <param name="completionToken">The work-item completion token.</param>
    /// <param name="lockTracker">Optional lock tracker used to emit missing unlocks on terminal completion.</param>
    /// <param name="orchestrationActivity">Optional active distributed trace activity.</param>
    /// <param name="requiresHistory">Whether history streaming is required.</param>
    /// <returns>The protobuf orchestrator response.</returns>
    internal static P.OrchestratorResponse ConstructOrchestratorResponse(
        string instanceId,
        string? executionId,
        string? customStatus,
        IEnumerable<OrchestratorAction>? actions,
        string completionToken,
        EntityLockTracker? lockTracker,
        Activity? orchestrationActivity,
        bool requiresHistory = false)
    {
        P.OrchestratorResponse response = new()
        {
            InstanceId = instanceId,
            CustomStatus = customStatus,
            CompletionToken = completionToken,
            OrchestrationTraceContext = new P.OrchestrationTraceContext
            {
                SpanID = orchestrationActivity?.SpanId.ToString(),
                SpanStartTime = orchestrationActivity?.StartTimeUtc.ToTimestamp(),
            },
            RequiresHistory = requiresHistory,
        };

        if (requiresHistory)
        {
            return response;
        }

        Check.NotNull(actions);
        foreach (OrchestratorAction action in actions)
        {
            P.OrchestratorAction protoAction = new() { Id = action.Id };

            P.TraceContext? CreateTraceContext()
            {
                if (orchestrationActivity is null)
                {
                    return null;
                }

                ActivitySpanId clientSpanId = ActivitySpanId.CreateRandom();
                ActivityContext clientActivityContext = new(
                    orchestrationActivity.TraceId,
                    clientSpanId,
                    orchestrationActivity.ActivityTraceFlags,
                    orchestrationActivity.TraceStateString);

                return ProtoUtils.CreateTraceContext(clientActivityContext);
            }

            switch (action)
            {
                case ScheduleTaskAction scheduleTask:
                    protoAction.ScheduleTask = new P.ScheduleTaskAction
                    {
                        Name = scheduleTask.Name,
                        Version = scheduleTask.Version,
                        Input = scheduleTask.Input,
                        ParentTraceContext = CreateTraceContext(),
                    };
                    if (scheduleTask.Tags is not null)
                    {
                        foreach (KeyValuePair<string, string> tag in scheduleTask.Tags)
                        {
                            protoAction.ScheduleTask.Tags[tag.Key] = tag.Value;
                        }
                    }

                    break;

                case CreateSubOrchestrationAction subOrch:
                    protoAction.CreateSubOrchestration = new P.CreateSubOrchestrationAction
                    {
                        Input = subOrch.Input,
                        InstanceId = subOrch.InstanceId,
                        Name = subOrch.Name,
                        Version = subOrch.Version,
                        ParentTraceContext = CreateTraceContext(),
                    };
                    if (subOrch.Tags is not null)
                    {
                        foreach (KeyValuePair<string, string> tag in subOrch.Tags)
                        {
                            protoAction.CreateSubOrchestration.Tags[tag.Key] = tag.Value;
                        }
                    }

                    break;

                case CreateTimerAction createTimer:
                    protoAction.CreateTimer = new P.CreateTimerAction
                    {
                        FireAt = createTimer.FireAt.ToTimestamp(),
                    };
                    break;

                case SendEventAction sendEvent:
                    protoAction.SendEvent = new P.SendEventAction
                    {
                        Instance = sendEvent.Instance.ToProtobuf(),
                        Name = sendEvent.EventName,
                        Data = sendEvent.EventData,
                    };
                    using (Activity? traceActivity = TraceHelper.StartTraceActivityForEventRaisedFromWorker(
                        sendEvent.EventName,
                        sendEvent.Instance.InstanceId,
                        instanceId,
                        executionId))
                    {
                        traceActivity?.Stop();
                    }

                    break;

                case SendEntityOperationSignalAction signalEntity:
                    protoAction.SendEntityMessage = new P.SendEntityMessageAction
                    {
                        EntityOperationSignaled = new P.EntityOperationSignaledEvent
                        {
                            RequestId = signalEntity.RequestId,
                            Operation = signalEntity.Operation,
                            Input = signalEntity.Input,
                            ScheduledTime = signalEntity.ScheduledTime.ToTimestamp(),
                            TargetInstanceId = signalEntity.TargetEntity.ToString(),
                        },
                    };
                    break;

                case SendEntityOperationCallAction callEntity:
                    protoAction.SendEntityMessage = new P.SendEntityMessageAction
                    {
                        EntityOperationCalled = new P.EntityOperationCalledEvent
                        {
                            RequestId = callEntity.RequestId,
                            Operation = callEntity.Operation,
                            Input = callEntity.Input,
                            ScheduledTime = callEntity.ScheduledTime.ToTimestamp(),
                            ParentInstanceId = callEntity.ParentInstanceId,
                            ParentExecutionId = callEntity.ParentExecutionId,
                            TargetInstanceId = callEntity.TargetEntity.ToString(),
                        },
                    };
                    break;

                case SendEntityLockRequestAction lockRequest:
                    P.EntityLockRequestedEvent protoLock = new()
                    {
                        CriticalSectionId = lockRequest.CriticalSectionId,
                        Position = lockRequest.Position,
                        ParentInstanceId = lockRequest.ParentInstanceId,
                        LockSet = { lockRequest.LockSet.Select(e => e.ToString()) },
                    };
                    protoAction.SendEntityMessage = new P.SendEntityMessageAction
                    {
                        EntityLockRequested = protoLock,
                    };
                    lockTracker?.TrackLockRequest(lockRequest.CriticalSectionId, lockRequest.LockSet.Select(e => e.ToString()));
                    break;

                case SendEntityUnlockAction unlockAction:
                    string targetId = unlockAction.TargetEntity.ToString();
                    protoAction.SendEntityMessage = new P.SendEntityMessageAction
                    {
                        EntityUnlockSent = new P.EntityUnlockSentEvent
                        {
                            CriticalSectionId = unlockAction.CriticalSectionId,
                            TargetInstanceId = targetId,
                            ParentInstanceId = unlockAction.ParentInstanceId,
                        },
                    };
                    lockTracker?.TrackUnlock(targetId);
                    break;

                case CompleteOrchestrationAction completeAction:
                    protoAction.CompleteOrchestration = new P.CompleteOrchestrationAction
                    {
                        CarryoverEvents = { completeAction.CarryoverEvents?.Select(e => e.ToProtobuf()) ?? [] },
                        NewVersion = completeAction.NewVersion,
                        OrchestrationStatus = completeAction.OrchestrationStatus.ToProtobuf(),
                        Result = completeAction.Result,
                    };
                    if (completeAction.Tags is not null)
                    {
                        foreach (KeyValuePair<string, string> tag in completeAction.Tags)
                        {
                            protoAction.CompleteOrchestration.Tags[tag.Key] = tag.Value;
                        }
                    }

                    if (completeAction.OrchestrationStatus == OrchestrationRuntimeStatus.Failed)
                    {
                        protoAction.CompleteOrchestration.FailureDetails = completeAction.FailureDetails.ToProtobuf();
                    }

                    break;

                case TerminateOrchestrationAction terminateAction:
                    protoAction.TerminateOrchestration = new P.TerminateOrchestrationAction
                    {
                        InstanceId = terminateAction.InstanceId,
                        Reason = terminateAction.Reason,
                        Recurse = terminateAction.Recurse,
                    };
                    break;

                default:
                    throw new NotSupportedException($"Unknown orchestrator action: {action.ActionType}");
            }

            response.Actions.Add(protoAction);
            if (protoAction.CompleteOrchestration is not null)
            {
                lockTracker?.InsertMissingUnlocks(response, protoAction);
            }
        }

        return response;
    }

    /// <summary>
    /// Converts a <see cref="P.EntityBatchRequest"/> to a native <see cref="EntityBatchRequest"/>.
    /// </summary>
    /// <param name="request">The protobuf entity batch request.</param>
    /// <returns>The native entity batch request.</returns>
    internal static EntityBatchRequest ToNativeEntityBatchRequest(this P.EntityBatchRequest request)
    {
        Check.NotNull(request);
        EntityInstanceId id = EntityInstanceId.FromString(request.InstanceId);
        List<EntityOperationRequest> operations = new(request.Operations.Count);
        foreach (P.OperationRequest op in request.Operations)
        {
            operations.Add(new EntityOperationRequest(
                op.Operation,
                op.RequestId,
                op.Input,
                op.TraceContext.ToTraceContext()));
        }

        return new EntityBatchRequest(id, request.EntityState, operations);
    }

    /// <summary>
    /// Converts a <see cref="P.EntityRequest"/> (V2) to a native <see cref="EntityBatchRequest"/> and DTS operation infos.
    /// </summary>
    /// <param name="entityRequest">The protobuf entity request.</param>
    /// <param name="batchRequest">The native entity batch request.</param>
    /// <param name="operationInfos">The DTS operation info list.</param>
    internal static void ToNativeEntityBatchRequest(
        this P.EntityRequest entityRequest,
        out EntityBatchRequest batchRequest,
        out List<P.OperationInfo> operationInfos)
    {
        Check.NotNull(entityRequest);
        EntityInstanceId id = EntityInstanceId.FromString(entityRequest.InstanceId);
        List<EntityOperationRequest> operations = new(entityRequest.OperationRequests.Count);
        operationInfos = new List<P.OperationInfo>(entityRequest.OperationRequests.Count);

        foreach (P.HistoryEvent op in entityRequest.OperationRequests)
        {
            if (op.EntityOperationSignaled is not null)
            {
                operations.Add(new EntityOperationRequest(
                    op.EntityOperationSignaled.Operation,
                    op.EntityOperationSignaled.RequestId,
                    op.EntityOperationSignaled.Input));
                operationInfos.Add(new P.OperationInfo
                {
                    RequestId = op.EntityOperationSignaled.RequestId,
                    ResponseDestination = null,
                });
            }
            else if (op.EntityOperationCalled is not null)
            {
                operations.Add(new EntityOperationRequest(
                    op.EntityOperationCalled.Operation,
                    op.EntityOperationCalled.RequestId,
                    op.EntityOperationCalled.Input));
                operationInfos.Add(new P.OperationInfo
                {
                    RequestId = op.EntityOperationCalled.RequestId,
                    ResponseDestination = new P.OrchestrationInstance
                    {
                        InstanceId = op.EntityOperationCalled.ParentInstanceId,
                        ExecutionId = op.EntityOperationCalled.ParentExecutionId,
                    },
                });
            }
        }

        batchRequest = new EntityBatchRequest(id, entityRequest.EntityState, operations);
    }

    /// <summary>
    /// Converts a native <see cref="EntityBatchResult"/> to a protobuf <see cref="P.EntityBatchResult"/>.
    /// </summary>
    /// <param name="result">The native entity batch result.</param>
    /// <param name="completionToken">Optional work-item completion token.</param>
    /// <param name="operationInfos">Optional DTS operation infos.</param>
    /// <returns>The protobuf entity batch result.</returns>
    internal static P.EntityBatchResult ToProtobuf(
        this EntityBatchResult result,
        string? completionToken = null,
        IEnumerable<P.OperationInfo>? operationInfos = null)
    {
        Check.NotNull(result);
        return new P.EntityBatchResult
        {
            EntityState = result.EntityState,
            FailureDetails = result.FailureDetails.ToProtobuf(),
            Actions = { result.Actions.Select(ToProtobuf) },
            Results = { result.Results.Select(ToProtobuf) },
            CompletionToken = completionToken ?? string.Empty,
            OperationInfos = { operationInfos ?? [] },
        };
    }

    /// <summary>
    /// Converts an exception to protobuf <see cref="P.TaskFailureDetails"/> using an optional native properties provider.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <param name="exceptionPropertiesProvider">Optional exception properties provider.</param>
    /// <returns>The protobuf failure details, or <c>null</c>.</returns>
    [return: NotNullIfNotNull(nameof(exception))]
    internal static P.TaskFailureDetails? ToProtobufFailureDetails(
        this Exception? exception,
        IExceptionPropertiesProvider? exceptionPropertiesProvider = null)
    {
        if (exception is null)
        {
            return null;
        }

        IDictionary<string, object?>? properties = exceptionPropertiesProvider?.GetExceptionProperties(exception);
        return TaskFailureDetails.FromException(exception, properties).ToProtobuf();
    }

    static P.OperationResult ToProtobuf(EntityOperationResult result)
    {
        if (result.FailureDetails is null)
        {
            return new P.OperationResult
            {
                Success = new P.OperationResultSuccess
                {
                    Result = result.Result,
                    StartTimeUtc = result.StartTimeUtc != default ? result.StartTimeUtc.ToTimestamp() : null,
                    EndTimeUtc = result.EndTimeUtc != default ? result.EndTimeUtc.ToTimestamp() : null,
                },
            };
        }

        return new P.OperationResult
        {
            Failure = new P.OperationResultFailure
            {
                FailureDetails = result.FailureDetails.ToProtobuf(),
                StartTimeUtc = result.StartTimeUtc != default ? result.StartTimeUtc.ToTimestamp() : null,
                EndTimeUtc = result.EndTimeUtc != default ? result.EndTimeUtc.ToTimestamp() : null,
            },
        };
    }

    static P.OperationAction ToProtobuf(EntityOperationAction action)
    {
        return action switch
        {
            SendSignalEntityAction signal => new P.OperationAction
            {
                SendSignal = new P.SendSignalAction
                {
                    Name = signal.Name,
                    Input = signal.Input,
                    InstanceId = signal.InstanceId,
                    ScheduledTime = signal.ScheduledTime.ToTimestamp(),
                    RequestTime = signal.RequestTime.ToTimestamp(),
                    ParentTraceContext = signal.ParentTraceContext.ToProtobuf(),
                },
            },
            StartNewOrchestrationEntityAction startOrch => BuildStartOrchestrationAction(startOrch),
            _ => throw new NotSupportedException($"Unsupported entity operation action '{action.GetType().Name}'."),
        };

        static P.OperationAction BuildStartOrchestrationAction(StartNewOrchestrationEntityAction startOrch)
        {
            P.StartNewOrchestrationAction protoStart = new()
            {
                Name = startOrch.Name,
                Input = startOrch.Input,
                Version = startOrch.Version,
                InstanceId = startOrch.InstanceId,
                ScheduledTime = startOrch.ScheduledStartTime.ToTimestamp(),
                RequestTime = startOrch.RequestTime.ToTimestamp(),
                ParentTraceContext = startOrch.ParentTraceContext.ToProtobuf(),
            };
            if (startOrch.Tags is not null)
            {
                foreach (KeyValuePair<string, string> tag in startOrch.Tags)
                {
                    protoStart.Tags[tag.Key] = tag.Value;
                }
            }

            return new P.OperationAction { StartNewOrchestration = protoStart };
        }
    }

    /// <summary>
    /// Tracks entity lock obligations across history replay and emitted actions so any remaining locks
    /// are explicitly released before a terminal completion action.
    /// </summary>
    internal sealed class EntityLockTracker
    {
        readonly string instanceId;
        readonly Dictionary<string, string> unlockObligations = new(StringComparer.Ordinal);

        public EntityLockTracker(string instanceId)
        {
            this.instanceId = instanceId;
        }

        public void ObserveHistoryEvent(HistoryEvent historyEvent)
        {
            switch (historyEvent)
            {
                case EntityLockRequestedEvent lockReq:
                    this.TrackLockRequest(lockReq.CriticalSectionId, lockReq.LockSet);
                    break;
                case EntityUnlockSentEvent unlock when unlock.TargetInstanceId is not null:
                    this.TrackUnlock(unlock.TargetInstanceId);
                    break;
            }
        }

        public void TrackLockRequest(string criticalSectionId, IEnumerable<string> lockSet)
        {
            foreach (string target in lockSet)
            {
                this.unlockObligations[target] = criticalSectionId;
            }
        }

        public void TrackUnlock(string targetInstanceId)
        {
            this.unlockObligations.Remove(targetInstanceId);
        }

        public void InsertMissingUnlocks(P.OrchestratorResponse response, P.OrchestratorAction completionAction)
        {
            if (this.unlockObligations.Count == 0)
            {
                return;
            }

            int index = response.Actions.IndexOf(completionAction);
            foreach ((string target, string criticalSectionId) in this.unlockObligations)
            {
                response.Actions.Insert(index++, new P.OrchestratorAction
                {
                    Id = completionAction.Id,
                    SendEntityMessage = new P.SendEntityMessageAction
                    {
                        EntityUnlockSent = new P.EntityUnlockSentEvent
                        {
                            CriticalSectionId = criticalSectionId,
                            TargetInstanceId = target,
                            ParentInstanceId = this.instanceId,
                        },
                    },
                });
            }

            this.unlockObligations.Clear();
        }
    }
}
