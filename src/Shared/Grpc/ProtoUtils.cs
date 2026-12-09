// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Buffers.Text;
using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Microsoft.DurableTask.History;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask;

/// <summary>
/// Protobuf conversion utilities shared between the gRPC client and worker.
/// </summary>
static class ProtoUtils
{
    /// <summary>
    /// Converts a protobuf <see cref="P.HistoryEvent"/> directly to an immutable native <see cref="HistoryEvent"/>.
    /// </summary>
    /// <param name="proto">The protobuf history event.</param>
    /// <returns>The immutable native history event.</returns>
    internal static HistoryEvent ConvertHistoryEvent(P.HistoryEvent proto)
    {
        Check.NotNull(proto);

        int id = proto.EventId;
        DateTimeOffset ts = proto.Timestamp?.ToDateTimeOffset() ?? default;

        return proto.EventTypeCase switch
        {
            P.HistoryEvent.EventTypeOneofCase.ExecutionStarted => new ExecutionStartedEvent(
                id,
                ts,
                proto.ExecutionStarted.Name,
                proto.ExecutionStarted.Version,
                proto.ExecutionStarted.Input,
                proto.ExecutionStarted.OrchestrationInstance.ToOrchestrationInstance(),
                proto.ExecutionStarted.ParentInstance is { } p
                    ? new ParentInstanceInfo(
                        p.TaskScheduledId,
                        p.Name,
                        p.Version,
                        p.OrchestrationInstance.ToOrchestrationInstance())
                    : null,
                proto.ExecutionStarted.ScheduledStartTimestamp?.ToDateTimeOffset(),
                proto.ExecutionStarted.ParentTraceContext.ToTraceContext(),
                proto.ExecutionStarted.OrchestrationSpanID,
                CopyTags(proto.ExecutionStarted.Tags)),

            P.HistoryEvent.EventTypeOneofCase.ExecutionCompleted => new ExecutionCompletedEvent(
                id,
                ts,
                proto.ExecutionCompleted.OrchestrationStatus.ToRuntimeStatus(),
                proto.ExecutionCompleted.Result,
                proto.ExecutionCompleted.FailureDetails.ToTaskFailureDetails()),

            P.HistoryEvent.EventTypeOneofCase.ExecutionTerminated => new ExecutionTerminatedEvent(
                id,
                ts,
                proto.ExecutionTerminated.Input,
                proto.ExecutionTerminated.Recurse),

            P.HistoryEvent.EventTypeOneofCase.ExecutionSuspended => new ExecutionSuspendedEvent(
                id,
                ts,
                proto.ExecutionSuspended.Input),

            P.HistoryEvent.EventTypeOneofCase.ExecutionResumed => new ExecutionResumedEvent(
                id,
                ts,
                proto.ExecutionResumed.Input),

            P.HistoryEvent.EventTypeOneofCase.ExecutionRewound => new ExecutionRewoundEvent(
                id,
                ts,
                proto.ExecutionRewound.Reason,
                proto.ExecutionRewound.ParentExecutionId,
                proto.ExecutionRewound.InstanceId,
                proto.ExecutionRewound.ParentTraceContext.ToTraceContext(),
                proto.ExecutionRewound.Name,
                proto.ExecutionRewound.Version,
                proto.ExecutionRewound.Input,
                proto.ExecutionRewound.ParentInstance is { } rp
                    ? new ParentInstanceInfo(
                        rp.TaskScheduledId,
                        rp.Name,
                        rp.Version,
                        rp.OrchestrationInstance.ToOrchestrationInstance())
                    : null,
                CopyTags(proto.ExecutionRewound.Tags)),

            P.HistoryEvent.EventTypeOneofCase.TaskScheduled => new TaskScheduledEvent(
                id,
                ts,
                proto.TaskScheduled.Name,
                proto.TaskScheduled.Version,
                proto.TaskScheduled.Input,
                proto.TaskScheduled.ParentTraceContext.ToTraceContext(),
                CopyTags(proto.TaskScheduled.Tags)),

            P.HistoryEvent.EventTypeOneofCase.TaskCompleted => new TaskCompletedEvent(
                id,
                ts,
                proto.TaskCompleted.TaskScheduledId,
                proto.TaskCompleted.Result),

            P.HistoryEvent.EventTypeOneofCase.TaskFailed => new TaskFailedEvent(
                id,
                ts,
                proto.TaskFailed.TaskScheduledId,
                proto.TaskFailed.FailureDetails.ToTaskFailureDetails()),

            P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceCreated => new SubOrchestrationInstanceCreatedEvent(
                id,
                ts,
                proto.SubOrchestrationInstanceCreated.InstanceId,
                proto.SubOrchestrationInstanceCreated.Name,
                proto.SubOrchestrationInstanceCreated.Version,
                proto.SubOrchestrationInstanceCreated.Input,
                proto.SubOrchestrationInstanceCreated.ParentTraceContext.ToTraceContext(),
                CopyTags(proto.SubOrchestrationInstanceCreated.Tags)),

            P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceCompleted => new SubOrchestrationInstanceCompletedEvent(
                id,
                ts,
                proto.SubOrchestrationInstanceCompleted.TaskScheduledId,
                proto.SubOrchestrationInstanceCompleted.Result),

            P.HistoryEvent.EventTypeOneofCase.SubOrchestrationInstanceFailed => new SubOrchestrationInstanceFailedEvent(
                id,
                ts,
                proto.SubOrchestrationInstanceFailed.TaskScheduledId,
                proto.SubOrchestrationInstanceFailed.FailureDetails.ToTaskFailureDetails()),

            P.HistoryEvent.EventTypeOneofCase.TimerCreated => new TimerCreatedEvent(
                id,
                ts,
                proto.TimerCreated.FireAt?.ToDateTimeOffset() ?? default),

            P.HistoryEvent.EventTypeOneofCase.TimerFired => new TimerFiredEvent(
                EventId: -1,
                ts,
                proto.TimerFired.FireAt?.ToDateTimeOffset() ?? default,
                proto.TimerFired.TimerId),

            P.HistoryEvent.EventTypeOneofCase.OrchestratorStarted => new OrchestratorStartedEvent(id, ts),

            P.HistoryEvent.EventTypeOneofCase.OrchestratorCompleted => new OrchestratorCompletedEvent(id, ts),

            P.HistoryEvent.EventTypeOneofCase.EventSent => new EventSentEvent(
                id,
                ts,
                proto.EventSent.InstanceId,
                proto.EventSent.Name,
                proto.EventSent.Input),

            P.HistoryEvent.EventTypeOneofCase.EventRaised => new EventRaisedEvent(
                id,
                ts,
                proto.EventRaised.Name,
                proto.EventRaised.Input),

            P.HistoryEvent.EventTypeOneofCase.GenericEvent => new GenericEvent(
                id,
                ts,
                proto.GenericEvent.Data),

            P.HistoryEvent.EventTypeOneofCase.ContinueAsNew => new ContinueAsNewEvent(
                id,
                ts,
                proto.ContinueAsNew.Input),

            P.HistoryEvent.EventTypeOneofCase.HistoryState => new HistoryStateEvent(
                id,
                ts,
                new HistoryOrchestrationState(
                    proto.HistoryState.OrchestrationState.InstanceId,
                    proto.HistoryState.OrchestrationState.Name,
                    proto.HistoryState.OrchestrationState.Version,
                    proto.HistoryState.OrchestrationState.OrchestrationStatus.ToRuntimeStatus(),
                    proto.HistoryState.OrchestrationState.CreatedTimestamp?.ToDateTimeOffset() ?? default,
                    proto.HistoryState.OrchestrationState.LastUpdatedTimestamp?.ToDateTimeOffset() ?? default,
                    proto.HistoryState.OrchestrationState.ScheduledStartTimestamp?.ToDateTimeOffset(),
                    proto.HistoryState.OrchestrationState.Input,
                    proto.HistoryState.OrchestrationState.Output,
                    proto.HistoryState.OrchestrationState.CustomStatus,
                    proto.HistoryState.OrchestrationState.FailureDetails.ToTaskFailureDetails(),
                    CopyTags(proto.HistoryState.OrchestrationState.Tags))),

            P.HistoryEvent.EventTypeOneofCase.EntityOperationSignaled => new EntityOperationSignaledEvent(
                id,
                ts,
                proto.EntityOperationSignaled.RequestId,
                proto.EntityOperationSignaled.Operation,
                proto.EntityOperationSignaled.ScheduledTime?.ToDateTimeOffset(),
                proto.EntityOperationSignaled.Input,
                proto.EntityOperationSignaled.TargetInstanceId),

            P.HistoryEvent.EventTypeOneofCase.EntityOperationCalled => new EntityOperationCalledEvent(
                id,
                ts,
                proto.EntityOperationCalled.RequestId,
                proto.EntityOperationCalled.Operation,
                proto.EntityOperationCalled.ScheduledTime?.ToDateTimeOffset(),
                proto.EntityOperationCalled.Input,
                proto.EntityOperationCalled.ParentInstanceId,
                proto.EntityOperationCalled.ParentExecutionId,
                proto.EntityOperationCalled.TargetInstanceId),

            P.HistoryEvent.EventTypeOneofCase.EntityOperationCompleted => new EntityOperationCompletedEvent(
                id,
                ts,
                proto.EntityOperationCompleted.RequestId,
                proto.EntityOperationCompleted.Output),

            P.HistoryEvent.EventTypeOneofCase.EntityOperationFailed => new EntityOperationFailedEvent(
                id,
                ts,
                proto.EntityOperationFailed.RequestId,
                proto.EntityOperationFailed.FailureDetails.ToTaskFailureDetails()),

            P.HistoryEvent.EventTypeOneofCase.EntityLockRequested => new EntityLockRequestedEvent(
                id,
                ts,
                proto.EntityLockRequested.CriticalSectionId,
                [.. proto.EntityLockRequested.LockSet],
                proto.EntityLockRequested.Position,
                proto.EntityLockRequested.ParentInstanceId),

            P.HistoryEvent.EventTypeOneofCase.EntityLockGranted => new EntityLockGrantedEvent(
                id,
                ts,
                proto.EntityLockGranted.CriticalSectionId),

            P.HistoryEvent.EventTypeOneofCase.EntityUnlockSent => new EntityUnlockSentEvent(
                id,
                ts,
                proto.EntityUnlockSent.CriticalSectionId,
                proto.EntityUnlockSent.ParentInstanceId,
                proto.EntityUnlockSent.TargetInstanceId),

            _ => throw new NotSupportedException($"Deserialization of {proto.EventTypeCase} is not supported."),
        };
    }

    /// <summary>
    /// Converts a native <see cref="HistoryEvent"/> to a protobuf <see cref="P.HistoryEvent"/>.
    /// </summary>
    /// <param name="historyEvent">The native history event.</param>
    /// <returns>The protobuf history event.</returns>
    internal static P.HistoryEvent ToProtobuf(this HistoryEvent historyEvent)
    {
        Check.NotNull(historyEvent);

        P.HistoryEvent proto = new()
        {
            EventId = historyEvent.EventId,
            Timestamp = historyEvent.Timestamp.ToTimestamp(),
        };

        switch (historyEvent)
        {
            case EventRaisedEvent eventRaised:
                proto.EventRaised = new P.EventRaisedEvent
                {
                    Name = eventRaised.Name,
                    Input = eventRaised.Input,
                };
                return proto;
            default:
                throw new ArgumentException($"Unsupported history event type '{historyEvent.EventType}'.", nameof(historyEvent));
        }
    }

    /// <summary>
    /// Converts a <see cref="DateTime"/> to a gRPC <see cref="Timestamp"/>.
    /// </summary>
    /// <param name="dateTime">The date-time to convert.</param>
    /// <returns>The gRPC timestamp.</returns>
    internal static Timestamp ToTimestamp(this DateTime dateTime)
    {
        if (dateTime.Kind == DateTimeKind.Unspecified)
        {
            dateTime = DateTime.SpecifyKind(dateTime, DateTimeKind.Utc);
        }
        else if (dateTime.Kind == DateTimeKind.Local)
        {
            dateTime = dateTime.ToUniversalTime();
        }

        return Timestamp.FromDateTime(dateTime);
    }

    /// <summary>
    /// Converts a nullable <see cref="DateTime"/> to a gRPC <see cref="Timestamp"/>.
    /// </summary>
    /// <param name="dateTime">The date-time to convert.</param>
    /// <returns>The gRPC timestamp, or <c>null</c>.</returns>
    internal static Timestamp? ToTimestamp(this DateTime? dateTime)
        => dateTime.HasValue ? dateTime.Value.ToTimestamp() : null;

    /// <summary>
    /// Converts a <see cref="DateTimeOffset"/> to a gRPC <see cref="Timestamp"/>.
    /// </summary>
    /// <param name="dateTime">The date-time offset to convert.</param>
    /// <returns>The gRPC timestamp.</returns>
    internal static Timestamp ToTimestamp(this DateTimeOffset dateTime) => Timestamp.FromDateTimeOffset(dateTime);

    /// <summary>
    /// Converts a nullable <see cref="DateTimeOffset"/> to a gRPC <see cref="Timestamp"/>.
    /// </summary>
    /// <param name="dateTime">The date-time offset to convert.</param>
    /// <returns>The gRPC timestamp, or <c>null</c>.</returns>
    internal static Timestamp? ToTimestamp(this DateTimeOffset? dateTime)
        => dateTime.HasValue ? dateTime.Value.ToTimestamp() : null;

    /// <summary>
    /// Creates a protobuf trace context from an <see cref="ActivityContext"/>.
    /// </summary>
    /// <param name="activityContext">The activity context.</param>
    /// <returns>The protobuf trace context.</returns>
    internal static P.TraceContext CreateTraceContext(ActivityContext activityContext)
    {
        return new P.TraceContext
        {
            TraceParent = $"00-{activityContext.TraceId}-{activityContext.SpanId}-0{activityContext.TraceFlags:d}",
            TraceState = activityContext.TraceState,
        };
    }

    /// <summary>
    /// Converts a protobuf <see cref="P.TraceContext"/> to a native <see cref="TraceContext"/>.
    /// </summary>
    /// <param name="traceContext">The protobuf trace context.</param>
    /// <returns>The native trace context, or <c>null</c>.</returns>
    [return: NotNullIfNotNull(nameof(traceContext))]
    internal static TraceContext? ToTraceContext(this P.TraceContext? traceContext)
    {
        if (traceContext is null)
        {
            return null;
        }

        return new TraceContext(traceContext.TraceParent, traceContext.TraceState);
    }

    /// <summary>
    /// Converts a native <see cref="TraceContext"/> to a protobuf <see cref="P.TraceContext"/>.
    /// </summary>
    /// <param name="traceContext">The native trace context.</param>
    /// <returns>The protobuf trace context, or <c>null</c>.</returns>
    [return: NotNullIfNotNull(nameof(traceContext))]
    internal static P.TraceContext? ToProtobuf(this TraceContext? traceContext)
    {
        if (traceContext is null)
        {
            return null;
        }

        return new P.TraceContext
        {
            TraceParent = traceContext.TraceParent,
            TraceState = traceContext.TraceState,
        };
    }

    /// <summary>
    /// Converts a protobuf <see cref="P.OrchestrationStatus"/> to <see cref="OrchestrationRuntimeStatus"/>.
    /// </summary>
    /// <param name="status">The protobuf status.</param>
    /// <returns>The native runtime status.</returns>
    internal static OrchestrationRuntimeStatus ToRuntimeStatus(this P.OrchestrationStatus status)
    {
#pragma warning disable CS0618 // ContinuedAsNew is kept for wire mapping.
        return status switch
        {
            P.OrchestrationStatus.Running => OrchestrationRuntimeStatus.Running,
            P.OrchestrationStatus.Completed => OrchestrationRuntimeStatus.Completed,
            P.OrchestrationStatus.ContinuedAsNew => OrchestrationRuntimeStatus.ContinuedAsNew,
            P.OrchestrationStatus.Failed => OrchestrationRuntimeStatus.Failed,
            P.OrchestrationStatus.Terminated => OrchestrationRuntimeStatus.Terminated,
            P.OrchestrationStatus.Pending => OrchestrationRuntimeStatus.Pending,
            P.OrchestrationStatus.Suspended => OrchestrationRuntimeStatus.Suspended,
            P.OrchestrationStatus.Canceled => OrchestrationRuntimeStatus.Terminated,
            _ => (OrchestrationRuntimeStatus)(int)status,
        };
#pragma warning restore CS0618
    }

    /// <summary>
    /// Converts a native <see cref="OrchestrationRuntimeStatus"/> to <see cref="P.OrchestrationStatus"/>.
    /// </summary>
    /// <param name="status">The native status.</param>
    /// <returns>The protobuf status.</returns>
    internal static P.OrchestrationStatus ToProtobuf(this OrchestrationRuntimeStatus status)
    {
#pragma warning disable CS0618 // ContinuedAsNew is kept for wire mapping.
        return status switch
        {
            OrchestrationRuntimeStatus.Running => P.OrchestrationStatus.Running,
            OrchestrationRuntimeStatus.Completed => P.OrchestrationStatus.Completed,
            OrchestrationRuntimeStatus.ContinuedAsNew => P.OrchestrationStatus.ContinuedAsNew,
            OrchestrationRuntimeStatus.Failed => P.OrchestrationStatus.Failed,
            OrchestrationRuntimeStatus.Terminated => P.OrchestrationStatus.Terminated,
            OrchestrationRuntimeStatus.Pending => P.OrchestrationStatus.Pending,
            OrchestrationRuntimeStatus.Suspended => P.OrchestrationStatus.Suspended,
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown orchestration status."),
        };
#pragma warning restore CS0618
    }

    /// <summary>
    /// Converts a protobuf <see cref="P.OrchestrationInstance"/> to a native <see cref="OrchestrationInstance"/>.
    /// </summary>
    /// <param name="instance">The protobuf instance.</param>
    /// <returns>The native instance, or <c>null</c>.</returns>
    [return: NotNullIfNotNull(nameof(instance))]
    internal static OrchestrationInstance? ToOrchestrationInstance(this P.OrchestrationInstance? instance)
    {
        if (instance is null)
        {
            return null;
        }

        return new OrchestrationInstance(instance.InstanceId, instance.ExecutionId);
    }

    /// <summary>
    /// Converts a native <see cref="OrchestrationInstance"/> to a protobuf <see cref="P.OrchestrationInstance"/>.
    /// </summary>
    /// <param name="instance">The native instance.</param>
    /// <returns>The protobuf instance.</returns>
    internal static P.OrchestrationInstance ToProtobuf(this OrchestrationInstance instance)
    {
        return new P.OrchestrationInstance
        {
            InstanceId = instance.InstanceId,
            ExecutionId = instance.ExecutionId,
        };
    }

    /// <summary>
    /// Converts a protobuf <see cref="P.TaskFailureDetails"/> to a native <see cref="TaskFailureDetails"/>.
    /// </summary>
    /// <param name="failureDetails">The protobuf failure details.</param>
    /// <returns>The native failure details, or <c>null</c>.</returns>
    [return: NotNullIfNotNull(nameof(failureDetails))]
    internal static TaskFailureDetails? ToTaskFailureDetails(this P.TaskFailureDetails? failureDetails)
    {
        if (failureDetails is null)
        {
            return null;
        }

        return new TaskFailureDetails(
            failureDetails.ErrorType,
            failureDetails.ErrorMessage,
            failureDetails.StackTrace,
            failureDetails.InnerFailure.ToTaskFailureDetails(),
            ConvertProperties(failureDetails.Properties),
            failureDetails.IsNonRetriable);
    }

    /// <summary>
    /// Converts a native <see cref="TaskFailureDetails"/> to a protobuf <see cref="P.TaskFailureDetails"/>.
    /// </summary>
    /// <param name="failureDetails">The native failure details.</param>
    /// <returns>The protobuf failure details, or <c>null</c>.</returns>
    [return: NotNullIfNotNull(nameof(failureDetails))]
    internal static P.TaskFailureDetails? ToProtobuf(this TaskFailureDetails? failureDetails)
    {
        if (failureDetails is null)
        {
            return null;
        }

        P.TaskFailureDetails proto = new()
        {
            ErrorType = failureDetails.ErrorType ?? "(unknown)",
            ErrorMessage = failureDetails.ErrorMessage ?? "(unknown)",
            StackTrace = failureDetails.StackTrace,
            IsNonRetriable = failureDetails.IsNonRetriable,
            InnerFailure = failureDetails.InnerFailure.ToProtobuf(),
        };

        if (failureDetails.Properties is not null)
        {
            foreach (KeyValuePair<string, object?> kvp in failureDetails.Properties)
            {
                proto.Properties[kvp.Key] = ConvertObjectToValue(kvp.Value);
            }
        }

        return proto;
    }

    /// <summary>
    /// Gets the approximate byte count for a <see cref="P.TaskFailureDetails"/>.
    /// </summary>
    /// <param name="failureDetails">The failure details.</param>
    /// <returns>The approximate byte count.</returns>
    internal static int GetApproximateByteCount(this P.TaskFailureDetails failureDetails)
    {
        Encoding encoding = Encoding.UTF8;

        int byteCount = 0;
        if (failureDetails.ErrorType is not null)
        {
            byteCount += encoding.GetByteCount(failureDetails.ErrorType);
        }

        if (failureDetails.ErrorMessage is not null)
        {
            byteCount += encoding.GetByteCount(failureDetails.ErrorMessage);
        }

        if (failureDetails.StackTrace is not null)
        {
            byteCount += encoding.GetByteCount(failureDetails.StackTrace);
        }

        if (failureDetails.InnerFailure is not null)
        {
            byteCount += failureDetails.InnerFailure.GetApproximateByteCount();
        }

        return byteCount;
    }

    /// <summary>
    /// Decodes a protobuf message from a base64 string.
    /// </summary>
    /// <typeparam name="T">The message type.</typeparam>
    /// <param name="parser">The message parser.</param>
    /// <param name="encodedMessage">The base64-encoded message.</param>
    /// <returns>The decoded protobuf message.</returns>
    internal static T Base64Decode<T>(this MessageParser parser, string encodedMessage) where T : IMessage
    {
        int encodedByteCount = Encoding.UTF8.GetByteCount(encodedMessage);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(encodedByteCount);
        try
        {
            Encoding.UTF8.GetBytes(encodedMessage, 0, encodedMessage.Length, buffer, 0);
            OperationStatus status = Base64.DecodeFromUtf8InPlace(
                buffer.AsSpan(0, encodedByteCount),
                out int bytesWritten);
            if (status != OperationStatus.Done)
            {
                throw new ArgumentException(
                    $"Failed to base64-decode the '{typeof(T).Name}' payload: {status}", nameof(encodedMessage));
            }

            return (T)parser.ParseFrom(buffer, 0, bytesWritten);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Converts a protobuf <see cref="Value"/> to a CLR object.
    /// </summary>
    /// <param name="value">The protobuf value.</param>
    /// <returns>The converted CLR value.</returns>
    internal static object? ConvertValueToObject(Value value)
    {
        switch (value.KindCase)
        {
            case Value.KindOneofCase.NullValue:
                return null;
            case Value.KindOneofCase.NumberValue:
                return value.NumberValue;
            case Value.KindOneofCase.StringValue:
                string stringValue = value.StringValue;
                if (stringValue.StartsWith("dt:", StringComparison.Ordinal)
                    && DateTime.TryParse(stringValue[3..], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime date))
                {
                    return date;
                }

                if (stringValue.StartsWith("dto:", StringComparison.Ordinal)
                    && DateTimeOffset.TryParse(stringValue[4..], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto))
                {
                    return dto;
                }

                return stringValue;
            case Value.KindOneofCase.BoolValue:
                return value.BoolValue;
            case Value.KindOneofCase.StructValue:
                return value.StructValue.Fields.ToDictionary(
                    pair => pair.Key,
                    pair => ConvertValueToObject(pair.Value));
            case Value.KindOneofCase.ListValue:
                return value.ListValue.Values.Select(ConvertValueToObject).ToList();
            default:
                return JsonSerializer.Serialize(value);
        }
    }

    /// <summary>
    /// Converts a protobuf map of <see cref="Value"/> entries into a CLR dictionary.
    /// </summary>
    /// <param name="properties">The protobuf map.</param>
    /// <returns>A dictionary of converted values.</returns>
    internal static IDictionary<string, object?> ConvertProperties(MapField<string, Value> properties)
    {
        return properties.ToDictionary(
            kvp => kvp.Key,
            kvp => ConvertValueToObject(kvp.Value));
    }

    /// <summary>
    /// Converts a CLR object to a protobuf <see cref="Value"/>.
    /// </summary>
    /// <param name="obj">The CLR object.</param>
    /// <returns>The protobuf value.</returns>
    internal static Value ConvertObjectToValue(object? obj)
    {
        return obj switch
        {
            null => Value.ForNull(),
            string str => Value.ForString(str),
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
                Fields = { dict.ToDictionary(kvp => kvp.Key, kvp => ConvertObjectToValue(kvp.Value)) },
            }),
            IEnumerable e => Value.ForList(e.Cast<object?>().Select(ConvertObjectToValue).ToArray()),
            _ => Value.ForString(obj.ToString() ?? string.Empty),
        };
    }

    static IReadOnlyDictionary<string, string>? CopyTags(MapField<string, string> tags)
    {
        return tags.Count > 0 ? new Dictionary<string, string>(tags, StringComparer.Ordinal) : null;
    }
}
