// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.DurableTask.History;

namespace Microsoft.DurableTask.AzureBlobStorage.Serialization;

/// <summary>
/// Default <see cref="IHistoryLogSerializer"/> that encodes each <see cref="HistoryLogBatch"/> as a single UTF-8
/// NDJSON (JSON Lines) record terminated by <c>'\n'</c>.
/// </summary>
public sealed class NdjsonHistoryLogSerializer : IHistoryLogSerializer
{
    internal const string DefaultFileExtension = ".jsonl";
    internal const string DefaultContentType = "application/x-ndjson";

    static readonly byte[] TruncatedTailRecoveryMarkerBytes = Encoding.UTF8.GetBytes("\n{\"aborted\":true}\n");
    static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false,
    };

    /// <summary>
    /// Gets the default shared <see cref="NdjsonHistoryLogSerializer"/> instance.
    /// </summary>
    public static NdjsonHistoryLogSerializer Default { get; } = new();

    /// <inheritdoc/>
    public string FileExtension => DefaultFileExtension;

    /// <inheritdoc/>
    public string? ContentType => DefaultContentType;

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> Serialize(HistoryLogBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        ArrayBufferWriter<byte> buffer = new(1024);
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("events");
            writer.WriteStartArray();
            foreach (HistoryEvent historyEvent in batch.Events)
            {
                WriteHistoryEvent(writer, historyEvent);
            }

            writer.WriteEndArray();

            if (batch.HasCustomStatusUpdate)
            {
                writer.WriteBoolean("hasCustomStatus", true);
                if (batch.CustomStatus is not null)
                {
                    writer.WriteString("customStatus", batch.CustomStatus);
                }
                else
                {
                    writer.WriteNull("customStatus");
                }
            }

            if (batch.IsUnprocessedInput)
            {
                writer.WriteBoolean("unprocessed", true);
            }

            if (batch.OutboxMessages is { Count: > 0 })
            {
                writer.WritePropertyName("outbox");
                writer.WriteStartArray();
                foreach (OutboxMessageRecord msg in batch.OutboxMessages)
                {
                    WriteOutboxMessage(writer, msg);
                }

                writer.WriteEndArray();
            }

            if (batch.ProcessedMessageIds is { Count: > 0 })
            {
                writer.WritePropertyName("processedMsgIds");
                writer.WriteStartArray();
                foreach (string msgId in batch.ProcessedMessageIds)
                {
                    writer.WriteStringValue(msgId);
                }

                writer.WriteEndArray();
            }

            if (batch.AcknowledgedOutboxMessageIds is { Count: > 0 })
            {
                writer.WritePropertyName("outboxAcks");
                writer.WriteStartArray();
                foreach (string msgId in batch.AcknowledgedOutboxMessageIds)
                {
                    writer.WriteStringValue(msgId);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        Span<byte> newline = buffer.GetSpan(1);
        newline[0] = (byte)'\n';
        buffer.Advance(1);
        return buffer.WrittenMemory;
    }

    /// <inheritdoc/>
    public IReadOnlyList<HistoryLogBatch> Deserialize(ReadOnlyMemory<byte> data)
    {
        return this.Deserialize(data, out _);
    }

    /// <inheritdoc/>
    public IReadOnlyList<HistoryLogBatch> Deserialize(ReadOnlyMemory<byte> data, out bool hasTruncatedTail)
    {
        hasTruncatedTail = false;
        if (data.IsEmpty)
        {
            return [];
        }

        // Collect raw newline-delimited lines so we can distinguish an explicitly recovered
        // aborted multi-chunk write from mid-log corruption.
        List<(ReadOnlyMemory<byte> Line, bool HasNewline)> lines = [];
        ReadOnlySpan<byte> remaining = data.Span;
        int offset = 0;

        while (remaining.Length > 0)
        {
            int newlineIndex = remaining.IndexOf((byte)'\n');
            if (newlineIndex < 0)
            {
                ReadOnlyMemory<byte> tail = data.Slice(offset);
                if (!IsWhitespaceOnly(tail.Span))
                {
                    lines.Add((tail, HasNewline: false));
                }

                break;
            }

            ReadOnlyMemory<byte> line = data.Slice(offset, newlineIndex);
            if (!IsWhitespaceOnly(line.Span))
            {
                lines.Add((line, HasNewline: true));
            }

            int advance = newlineIndex + 1;
            offset += advance;
            remaining = remaining[advance..];
        }

        List<HistoryLogBatch> batches = new(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            (ReadOnlyMemory<byte> line, bool hasNewline) = lines[i];

            if (!hasNewline)
            {
                // Trailing bytes without a terminating newline indicate an uncommitted multi-chunk append
                // that crashed before the final block completed.
                hasTruncatedTail = true;
                break;
            }

            // Always honor an explicit abort marker on the next line BEFORE attempting to parse the current line,
            // because a crash could have occurred right after '}' and before '\n'.
            if (i + 1 < lines.Count && IsAbortedMarkerLine(lines[i + 1].Line))
            {
                i++;
                continue;
            }

            if (TryParseLine(line, out HistoryLogBatch? batch, out bool isAbortedMarker))
            {
                if (isAbortedMarker)
                {
                    continue;
                }

                if (batch is not null)
                {
                    batches.Add(batch);
                }

                continue;
            }

            throw new InvalidDataException($"Corrupt history log record at line {i + 1}.");
        }

        return batches;
    }

    /// <inheritdoc/>
    public ReadOnlyMemory<byte> GetTruncatedTailRecoveryMarker() => TruncatedTailRecoveryMarkerBytes;

    /// <summary>
    /// Serializes an <see cref="ActiveMarkerPayload"/> into UTF-8 JSON for storage in an <c>active/{id}</c> marker blob.
    /// </summary>
    /// <param name="payload">The active marker payload.</param>
    /// <returns>The UTF-8 JSON bytes.</returns>
    internal static ReadOnlyMemory<byte> SerializeActiveMarker(ActiveMarkerPayload payload)
    {
        ArrayBufferWriter<byte> buffer = new(512);
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("executionId", payload.ExecutionId);

            if (payload.PendingStart is not null)
            {
                writer.WritePropertyName("pendingStart");
                WriteHistoryEvent(writer, payload.PendingStart);
            }

            if (payload.CarryoverEvents is { Count: > 0 })
            {
                writer.WritePropertyName("carryover");
                writer.WriteStartArray();
                foreach (HistoryEvent ev in payload.CarryoverEvents)
                {
                    WriteHistoryEvent(writer, ev);
                }

                writer.WriteEndArray();
            }

            if (payload.RecentProcessedMessageIds is { Count: > 0 })
            {
                writer.WritePropertyName("recentMsgIds");
                writer.WriteStartArray();
                foreach (string id in payload.RecentProcessedMessageIds)
                {
                    writer.WriteStringValue(id);
                }

                writer.WriteEndArray();
            }

            if (payload.PendingOutbox is { Count: > 0 })
            {
                writer.WritePropertyName("pendingOutbox");
                writer.WriteStartArray();
                foreach (OutboxMessageRecord msg in payload.PendingOutbox)
                {
                    WriteOutboxMessage(writer, msg);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    /// <summary>
    /// Deserializes an <see cref="ActiveMarkerPayload"/> from an <c>active/{id}</c> marker blob.
    /// </summary>
    /// <param name="data">The UTF-8 JSON bytes.</param>
    /// <returns>The parsed payload, or <c>null</c> if the marker blob is empty.</returns>
    internal static ActiveMarkerPayload? DeserializeActiveMarker(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty || IsWhitespaceOnly(data.Span))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(data);
        JsonElement root = doc.RootElement;
        string executionId = GetOptionalString(root, "executionId") ?? string.Empty;

        ExecutionStartedEvent? pendingStart = null;
        if (root.TryGetProperty("pendingStart", out JsonElement startEl) && startEl.ValueKind == JsonValueKind.Object)
        {
            pendingStart = ReadHistoryEvent(startEl) as ExecutionStartedEvent;
        }

        List<HistoryEvent>? carryover = null;
        if (root.TryGetProperty("carryover", out JsonElement carryEl) && carryEl.ValueKind == JsonValueKind.Array)
        {
            carryover = new List<HistoryEvent>(carryEl.GetArrayLength());
            foreach (JsonElement item in carryEl.EnumerateArray())
            {
                carryover.Add(ReadHistoryEvent(item));
            }
        }

        List<string>? recentMsgIds = null;
        if (root.TryGetProperty("recentMsgIds", out JsonElement recentEl) && recentEl.ValueKind == JsonValueKind.Array)
        {
            recentMsgIds = new List<string>(recentEl.GetArrayLength());
            foreach (JsonElement item in recentEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                {
                    recentMsgIds.Add(id);
                }
            }
        }

        List<OutboxMessageRecord>? pendingOutbox = null;
        if (root.TryGetProperty("pendingOutbox", out JsonElement outboxEl) && outboxEl.ValueKind == JsonValueKind.Array)
        {
            pendingOutbox = new List<OutboxMessageRecord>(outboxEl.GetArrayLength());
            foreach (JsonElement item in outboxEl.EnumerateArray())
            {
                pendingOutbox.Add(ReadOutboxMessage(item));
            }
        }

        return new ActiveMarkerPayload(executionId, pendingStart, carryover, recentMsgIds, pendingOutbox);
    }

    static bool TryParseLine(ReadOnlyMemory<byte> line, out HistoryLogBatch? batch, out bool isAbortedMarker)
    {
        batch = null;
        isAbortedMarker = false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (GetOptionalBool(root, "aborted"))
            {
                isAbortedMarker = true;
                return true;
            }

            if (!root.TryGetProperty("events", out JsonElement eventsEl) || eventsEl.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            List<HistoryEvent> events = new(eventsEl.GetArrayLength());
            foreach (JsonElement eventEl in eventsEl.EnumerateArray())
            {
                events.Add(ReadHistoryEvent(eventEl));
            }

            bool hasCustomStatus = GetOptionalBool(root, "hasCustomStatus");
            string? customStatus = hasCustomStatus ? GetOptionalString(root, "customStatus") : null;
            bool unprocessed = GetOptionalBool(root, "unprocessed");

            List<OutboxMessageRecord>? outbox = null;
            if (root.TryGetProperty("outbox", out JsonElement outboxEl) && outboxEl.ValueKind == JsonValueKind.Array)
            {
                outbox = new List<OutboxMessageRecord>(outboxEl.GetArrayLength());
                foreach (JsonElement item in outboxEl.EnumerateArray())
                {
                    outbox.Add(ReadOutboxMessage(item));
                }
            }

            List<string>? processedMsgIds = null;
            if (root.TryGetProperty("processedMsgIds", out JsonElement msgIdsEl) && msgIdsEl.ValueKind == JsonValueKind.Array)
            {
                processedMsgIds = new List<string>(msgIdsEl.GetArrayLength());
                foreach (JsonElement item in msgIdsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                    {
                        processedMsgIds.Add(id);
                    }
                }
            }

            List<string>? outboxAcks = null;
            if (root.TryGetProperty("outboxAcks", out JsonElement acksEl) && acksEl.ValueKind == JsonValueKind.Array)
            {
                outboxAcks = new List<string>(acksEl.GetArrayLength());
                foreach (JsonElement item in acksEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                    {
                        outboxAcks.Add(id);
                    }
                }
            }

            batch = new HistoryLogBatch(events, customStatus, hasCustomStatus, unprocessed)
            {
                OutboxMessages = outbox,
                ProcessedMessageIds = processedMsgIds,
                AcknowledgedOutboxMessageIds = outboxAcks,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    static bool IsAbortedMarkerLine(ReadOnlyMemory<byte> line)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && GetOptionalBool(doc.RootElement, "aborted");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    static bool IsWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n')
            {
                return false;
            }
        }

        return true;
    }

    static void WriteHistoryEvent(Utf8JsonWriter writer, HistoryEvent historyEvent)
    {
        writer.WriteStartObject();
        writer.WriteString("type", historyEvent.EventType.ToString());
        writer.WriteNumber("id", historyEvent.EventId);
        writer.WriteString("ts", historyEvent.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

        switch (historyEvent)
        {
            case ExecutionStartedEvent e:
                writer.WriteString("name", e.Name);
                WriteOptionalString(writer, "version", e.Version);
                WriteOptionalString(writer, "input", e.Input);
                WriteOrchestrationInstance(writer, "instance", e.OrchestrationInstance);
                WriteParentInstance(writer, "parent", e.ParentInstance);
                WriteOptionalTimestamp(writer, "scheduledStart", e.ScheduledStartTimestamp);
                WriteTraceContext(writer, "trace", e.ParentTraceContext);
                WriteOptionalString(writer, "spanId", e.OrchestrationSpanId);
                WriteTags(writer, "tags", e.Tags);
                break;

            case ExecutionCompletedEvent e:
                writer.WriteString("status", e.OrchestrationStatus.ToString());
                WriteOptionalString(writer, "result", e.Result);
                WriteFailureDetails(writer, "failure", e.FailureDetails);
                break;

            case ExecutionTerminatedEvent e:
                WriteOptionalString(writer, "input", e.Input);
                if (e.Recurse)
                {
                    writer.WriteBoolean("recurse", true);
                }

                break;

            case ExecutionSuspendedEvent e:
                WriteOptionalString(writer, "input", e.Input);
                break;

            case ExecutionResumedEvent e:
                WriteOptionalString(writer, "input", e.Input);
                break;

            case ExecutionRewoundEvent e:
                WriteOptionalString(writer, "reason", e.Reason);
                WriteOptionalString(writer, "parentExecId", e.ParentExecutionId);
                WriteOptionalString(writer, "instanceId", e.InstanceId);
                WriteTraceContext(writer, "trace", e.ParentTraceContext);
                WriteOptionalString(writer, "name", e.Name);
                WriteOptionalString(writer, "version", e.Version);
                WriteOptionalString(writer, "input", e.Input);
                WriteParentInstance(writer, "parent", e.ParentInstance);
                WriteTags(writer, "tags", e.Tags);
                break;

            case OrchestratorStartedEvent:
            case OrchestratorCompletedEvent:
                break;

            case ContinueAsNewEvent e:
                WriteOptionalString(writer, "input", e.Input);
                break;

            case EventSentEvent e:
                writer.WriteString("instanceId", e.InstanceId);
                writer.WriteString("name", e.Name);
                WriteOptionalString(writer, "input", e.Input);
                break;

            case EventRaisedEvent e:
                writer.WriteString("name", e.Name);
                WriteOptionalString(writer, "input", e.Input);
                break;

            case GenericEvent e:
                WriteOptionalString(writer, "data", e.Data);
                break;

            case HistoryStateEvent e:
                WriteHistoryOrchestrationState(writer, "state", e.OrchestrationState);
                break;

            case TaskScheduledEvent e:
                writer.WriteString("name", e.Name);
                WriteOptionalString(writer, "version", e.Version);
                WriteOptionalString(writer, "input", e.Input);
                WriteTraceContext(writer, "trace", e.ParentTraceContext);
                WriteTags(writer, "tags", e.Tags);
                break;

            case TaskCompletedEvent e:
                writer.WriteNumber("taskId", e.TaskScheduledId);
                WriteOptionalString(writer, "result", e.Result);
                break;

            case TaskFailedEvent e:
                writer.WriteNumber("taskId", e.TaskScheduledId);
                WriteFailureDetails(writer, "failure", e.FailureDetails);
                break;

            case SubOrchestrationInstanceCreatedEvent e:
                writer.WriteString("instanceId", e.InstanceId);
                writer.WriteString("name", e.Name);
                WriteOptionalString(writer, "version", e.Version);
                WriteOptionalString(writer, "input", e.Input);
                WriteTraceContext(writer, "trace", e.ParentTraceContext);
                WriteTags(writer, "tags", e.Tags);
                break;

            case SubOrchestrationInstanceCompletedEvent e:
                writer.WriteNumber("taskId", e.TaskScheduledId);
                WriteOptionalString(writer, "result", e.Result);
                break;

            case SubOrchestrationInstanceFailedEvent e:
                writer.WriteNumber("taskId", e.TaskScheduledId);
                WriteFailureDetails(writer, "failure", e.FailureDetails);
                break;

            case TimerCreatedEvent e:
                writer.WriteString("fireAt", e.FireAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                break;

            case TimerFiredEvent e:
                writer.WriteString("fireAt", e.FireAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteNumber("timerId", e.TimerId);
                break;

            case EntityOperationSignaledEvent e:
                writer.WriteString("requestId", e.RequestId);
                writer.WriteString("operation", e.Operation);
                WriteOptionalTimestamp(writer, "scheduledTime", e.ScheduledTime);
                WriteOptionalString(writer, "input", e.Input);
                WriteOptionalString(writer, "targetInstanceId", e.TargetInstanceId);
                break;

            case EntityOperationCalledEvent e:
                writer.WriteString("requestId", e.RequestId);
                writer.WriteString("operation", e.Operation);
                WriteOptionalTimestamp(writer, "scheduledTime", e.ScheduledTime);
                WriteOptionalString(writer, "input", e.Input);
                WriteOptionalString(writer, "parentInstanceId", e.ParentInstanceId);
                WriteOptionalString(writer, "parentExecId", e.ParentExecutionId);
                WriteOptionalString(writer, "targetInstanceId", e.TargetInstanceId);
                WriteOptionalString(writer, "criticalSectionId", e.CriticalSectionId);
                break;

            case EntityOperationCompletedEvent e:
                writer.WriteString("requestId", e.RequestId);
                WriteOptionalString(writer, "output", e.Output);
                break;

            case EntityOperationFailedEvent e:
                writer.WriteString("requestId", e.RequestId);
                WriteFailureDetails(writer, "failure", e.FailureDetails);
                break;

            case EntityLockRequestedEvent e:
                writer.WriteString("criticalSectionId", e.CriticalSectionId);
                writer.WritePropertyName("lockSet");
                writer.WriteStartArray();
                foreach (string target in e.LockSet)
                {
                    writer.WriteStringValue(target);
                }

                writer.WriteEndArray();
                writer.WriteNumber("position", e.Position);
                WriteOptionalString(writer, "parentInstanceId", e.ParentInstanceId);
                WriteOptionalString(writer, "parentExecId", e.ParentExecutionId);
                break;

            case EntityLockGrantedEvent e:
                writer.WriteString("criticalSectionId", e.CriticalSectionId);
                break;

            case EntityUnlockSentEvent e:
                writer.WriteString("criticalSectionId", e.CriticalSectionId);
                WriteOptionalString(writer, "parentInstanceId", e.ParentInstanceId);
                WriteOptionalString(writer, "parentExecId", e.ParentExecutionId);
                WriteOptionalString(writer, "targetInstanceId", e.TargetInstanceId);
                break;

            default:
                throw new NotSupportedException($"Unsupported history event type '{historyEvent.GetType().Name}'.");
        }

        writer.WriteEndObject();
    }

    static HistoryEvent ReadHistoryEvent(JsonElement el)
    {
        string typeText = el.GetProperty("type").GetString()
            ?? throw new InvalidDataException("History event missing 'type'.");
        if (!Enum.TryParse(typeText, ignoreCase: false, out HistoryEventType eventType) || !Enum.IsDefined(eventType))
        {
            throw new InvalidDataException($"Unknown history event type '{typeText}'.");
        }

        int eventId = el.GetProperty("id").GetInt32();
        DateTimeOffset timestamp = ReadTimestamp(el.GetProperty("ts"));

        return eventType switch
        {
            HistoryEventType.ExecutionStarted => new ExecutionStartedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Name: el.GetProperty("name").GetString() ?? string.Empty,
                Version: GetOptionalString(el, "version"),
                Input: GetOptionalString(el, "input"),
                OrchestrationInstance: ReadOrchestrationInstance(el, "instance"),
                ParentInstance: ReadParentInstance(el, "parent"),
                ScheduledStartTimestamp: GetOptionalTimestamp(el, "scheduledStart"),
                ParentTraceContext: ReadTraceContext(el, "trace"),
                OrchestrationSpanId: GetOptionalString(el, "spanId"),
                Tags: ReadTags(el, "tags")),

            HistoryEventType.ExecutionCompleted => new ExecutionCompletedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                OrchestrationStatus: Enum.Parse<OrchestrationRuntimeStatus>(el.GetProperty("status").GetString()!),
                Result: GetOptionalString(el, "result"),
                FailureDetails: ReadFailureDetails(el, "failure")),

            HistoryEventType.ExecutionTerminated => new ExecutionTerminatedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Input: GetOptionalString(el, "input"),
                Recurse: GetOptionalBool(el, "recurse")),

            HistoryEventType.ExecutionSuspended => new ExecutionSuspendedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Input: GetOptionalString(el, "input")),

            HistoryEventType.ExecutionResumed => new ExecutionResumedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Input: GetOptionalString(el, "input")),

            HistoryEventType.ExecutionRewound => new ExecutionRewoundEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Reason: GetOptionalString(el, "reason"),
                ParentExecutionId: GetOptionalString(el, "parentExecId"),
                InstanceId: GetOptionalString(el, "instanceId"),
                ParentTraceContext: ReadTraceContext(el, "trace"),
                Name: GetOptionalString(el, "name"),
                Version: GetOptionalString(el, "version"),
                Input: GetOptionalString(el, "input"),
                ParentInstance: ReadParentInstance(el, "parent"),
                Tags: ReadTags(el, "tags")),

            HistoryEventType.OrchestratorStarted => new OrchestratorStartedEvent(eventId, timestamp),

            HistoryEventType.OrchestratorCompleted => new OrchestratorCompletedEvent(eventId, timestamp),

            HistoryEventType.ContinueAsNew => new ContinueAsNewEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Input: GetOptionalString(el, "input")),

            HistoryEventType.EventSent => new EventSentEvent(
                EventId: eventId,
                Timestamp: timestamp,
                InstanceId: el.GetProperty("instanceId").GetString() ?? string.Empty,
                Name: el.GetProperty("name").GetString() ?? string.Empty,
                Input: GetOptionalString(el, "input")),

            HistoryEventType.EventRaised => new EventRaisedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Name: el.GetProperty("name").GetString() ?? string.Empty,
                Input: GetOptionalString(el, "input")),

            HistoryEventType.GenericEvent => new GenericEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Data: GetOptionalString(el, "data")),

            HistoryEventType.HistoryState => new HistoryStateEvent(
                EventId: eventId,
                Timestamp: timestamp,
                OrchestrationState: ReadHistoryOrchestrationState(el.GetProperty("state"))),

            HistoryEventType.TaskScheduled => new TaskScheduledEvent(
                EventId: eventId,
                Timestamp: timestamp,
                Name: el.GetProperty("name").GetString() ?? string.Empty,
                Version: GetOptionalString(el, "version"),
                Input: GetOptionalString(el, "input"),
                ParentTraceContext: ReadTraceContext(el, "trace"),
                Tags: ReadTags(el, "tags")),

            HistoryEventType.TaskCompleted => new TaskCompletedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                TaskScheduledId: el.GetProperty("taskId").GetInt32(),
                Result: GetOptionalString(el, "result")),

            HistoryEventType.TaskFailed => new TaskFailedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                TaskScheduledId: el.GetProperty("taskId").GetInt32(),
                FailureDetails: ReadFailureDetails(el, "failure")),

            HistoryEventType.SubOrchestrationInstanceCreated => new SubOrchestrationInstanceCreatedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                InstanceId: el.GetProperty("instanceId").GetString() ?? string.Empty,
                Name: el.GetProperty("name").GetString() ?? string.Empty,
                Version: GetOptionalString(el, "version"),
                Input: GetOptionalString(el, "input"),
                ParentTraceContext: ReadTraceContext(el, "trace"),
                Tags: ReadTags(el, "tags")),

            HistoryEventType.SubOrchestrationInstanceCompleted => new SubOrchestrationInstanceCompletedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                TaskScheduledId: el.GetProperty("taskId").GetInt32(),
                Result: GetOptionalString(el, "result")),

            HistoryEventType.SubOrchestrationInstanceFailed => new SubOrchestrationInstanceFailedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                TaskScheduledId: el.GetProperty("taskId").GetInt32(),
                FailureDetails: ReadFailureDetails(el, "failure")),

            HistoryEventType.TimerCreated => new TimerCreatedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                FireAt: ReadTimestamp(el.GetProperty("fireAt"))),

            HistoryEventType.TimerFired => new TimerFiredEvent(
                EventId: eventId,
                Timestamp: timestamp,
                FireAt: ReadTimestamp(el.GetProperty("fireAt")),
                TimerId: el.GetProperty("timerId").GetInt32()),

            HistoryEventType.EntityOperationSignaled => new EntityOperationSignaledEvent(
                EventId: eventId,
                Timestamp: timestamp,
                RequestId: el.GetProperty("requestId").GetString() ?? string.Empty,
                Operation: el.GetProperty("operation").GetString() ?? string.Empty,
                ScheduledTime: GetOptionalTimestamp(el, "scheduledTime"),
                Input: GetOptionalString(el, "input"),
                TargetInstanceId: GetOptionalString(el, "targetInstanceId")),

            HistoryEventType.EntityOperationCalled => new EntityOperationCalledEvent(
                EventId: eventId,
                Timestamp: timestamp,
                RequestId: el.GetProperty("requestId").GetString() ?? string.Empty,
                Operation: el.GetProperty("operation").GetString() ?? string.Empty,
                ScheduledTime: GetOptionalTimestamp(el, "scheduledTime"),
                Input: GetOptionalString(el, "input"),
                ParentInstanceId: GetOptionalString(el, "parentInstanceId"),
                ParentExecutionId: GetOptionalString(el, "parentExecId"),
                TargetInstanceId: GetOptionalString(el, "targetInstanceId"))
            {
                CriticalSectionId = GetOptionalString(el, "criticalSectionId"),
            },

            HistoryEventType.EntityOperationCompleted => new EntityOperationCompletedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                RequestId: el.GetProperty("requestId").GetString() ?? string.Empty,
                Output: GetOptionalString(el, "output")),

            HistoryEventType.EntityOperationFailed => new EntityOperationFailedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                RequestId: el.GetProperty("requestId").GetString() ?? string.Empty,
                FailureDetails: ReadFailureDetails(el, "failure")),

            HistoryEventType.EntityLockRequested => new EntityLockRequestedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                CriticalSectionId: el.GetProperty("criticalSectionId").GetString() ?? string.Empty,
                LockSet: ReadStringArray(el, "lockSet") ?? [],
                Position: el.TryGetProperty("position", out JsonElement posEl) ? posEl.GetInt32() : 0,
                ParentInstanceId: GetOptionalString(el, "parentInstanceId"))
            {
                ParentExecutionId = GetOptionalString(el, "parentExecId"),
            },

            HistoryEventType.EntityLockGranted => new EntityLockGrantedEvent(
                EventId: eventId,
                Timestamp: timestamp,
                CriticalSectionId: el.GetProperty("criticalSectionId").GetString() ?? string.Empty),

            HistoryEventType.EntityUnlockSent => new EntityUnlockSentEvent(
                EventId: eventId,
                Timestamp: timestamp,
                CriticalSectionId: el.GetProperty("criticalSectionId").GetString() ?? string.Empty,
                ParentInstanceId: GetOptionalString(el, "parentInstanceId"),
                TargetInstanceId: GetOptionalString(el, "targetInstanceId"))
            {
                ParentExecutionId = GetOptionalString(el, "parentExecId"),
            },

            _ => throw new NotSupportedException($"Unsupported history event type '{eventType}'."),
        };
    }

    static void WriteOptionalString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    static void WriteOptionalTimestamp(Utf8JsonWriter writer, string name, DateTimeOffset? value)
    {
        if (value is { } ts)
        {
            writer.WriteString(name, ts.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }
    }

    static void WriteOrchestrationInstance(Utf8JsonWriter writer, string name, OrchestrationInstance? instance)
    {
        if (instance is null)
        {
            return;
        }

        writer.WritePropertyName(name);
        writer.WriteStartObject();
        writer.WriteString("instanceId", instance.InstanceId);
        WriteOptionalString(writer, "executionId", instance.ExecutionId);
        writer.WriteEndObject();
    }

    static OrchestrationInstance? ReadOrchestrationInstance(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new OrchestrationInstance(
            obj.GetProperty("instanceId").GetString() ?? string.Empty,
            GetOptionalString(obj, "executionId"));
    }

    static void WriteParentInstance(Utf8JsonWriter writer, string name, ParentInstanceInfo? parent)
    {
        if (parent is null)
        {
            return;
        }

        writer.WritePropertyName(name);
        writer.WriteStartObject();
        writer.WriteNumber("taskId", parent.TaskScheduledId);
        WriteOptionalString(writer, "name", parent.Name);
        WriteOptionalString(writer, "version", parent.Version);
        WriteOrchestrationInstance(writer, "instance", parent.OrchestrationInstance);
        writer.WriteEndObject();
    }

    static ParentInstanceInfo? ReadParentInstance(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new ParentInstanceInfo(
            TaskScheduledId: obj.GetProperty("taskId").GetInt32(),
            Name: GetOptionalString(obj, "name"),
            Version: GetOptionalString(obj, "version"),
            OrchestrationInstance: ReadOrchestrationInstance(obj, "instance"));
    }

    static void WriteTraceContext(Utf8JsonWriter writer, string name, TraceContext? trace)
    {
        if (trace is null)
        {
            return;
        }

        writer.WritePropertyName(name);
        writer.WriteStartObject();
        writer.WriteString("parent", trace.TraceParent);
        WriteOptionalString(writer, "state", trace.TraceState);
        writer.WriteEndObject();
    }

    static TraceContext? ReadTraceContext(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new TraceContext(
            obj.GetProperty("parent").GetString() ?? string.Empty,
            GetOptionalString(obj, "state"));
    }

    static void WriteTags(Utf8JsonWriter writer, string name, IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return;
        }

        writer.WritePropertyName(name);
        writer.WriteStartObject();
        foreach (KeyValuePair<string, string> pair in tags)
        {
            writer.WriteString(pair.Key, pair.Value);
        }

        writer.WriteEndObject();
    }

    static Dictionary<string, string>? ReadTags(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, string> dict = new(StringComparer.Ordinal);
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.GetString() ?? string.Empty;
        }

        return dict;
    }

    static void WriteFailureDetails(Utf8JsonWriter writer, string name, TaskFailureDetails? details)
    {
        if (details is null)
        {
            return;
        }

        writer.WritePropertyName(name);
        writer.WriteStartObject();
        writer.WriteString("errorType", details.ErrorType);
        writer.WriteString("errorMessage", details.ErrorMessage);
        WriteOptionalString(writer, "stackTrace", details.StackTrace);
        if (details.IsNonRetriable)
        {
            writer.WriteBoolean("nonRetriable", true);
        }

        if (details.Properties is { Count: > 0 })
        {
            writer.WritePropertyName("properties");
            writer.WriteStartObject();
            foreach (KeyValuePair<string, object?> prop in details.Properties)
            {
                writer.WritePropertyName(prop.Key);
                WriteDynamicValue(writer, prop.Value);
            }

            writer.WriteEndObject();
        }

        WriteFailureDetails(writer, "inner", details.InnerFailure);
        writer.WriteEndObject();
    }

    static TaskFailureDetails? ReadFailureDetails(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out JsonElement obj) || obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, object?>? properties = null;
        if (obj.TryGetProperty("properties", out JsonElement propsEl) && propsEl.ValueKind == JsonValueKind.Object)
        {
            properties = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (JsonProperty prop in propsEl.EnumerateObject())
            {
                properties[prop.Name] = ReadDynamicValue(prop.Value);
            }
        }

        return new TaskFailureDetails(
            ErrorType: obj.GetProperty("errorType").GetString() ?? string.Empty,
            ErrorMessage: obj.GetProperty("errorMessage").GetString() ?? string.Empty,
            StackTrace: GetOptionalString(obj, "stackTrace"),
            InnerFailure: ReadFailureDetails(obj, "inner"),
            Properties: properties,
            IsNonRetriable: GetOptionalBool(obj, "nonRetriable"));
    }

    static void WriteDynamicValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case DateTime dt:
                writer.WriteStringValue(dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                break;
            case JsonElement je:
                je.WriteTo(writer);
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    static object? ReadDynamicValue(JsonElement el)
    {
        return el.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => el.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when el.TryGetInt32(out int i) => i,
            JsonValueKind.Number when el.TryGetInt64(out long l) => l,
            JsonValueKind.Number => el.GetDouble(),
            _ => el.GetRawText(),
        };
    }

    static void WriteHistoryOrchestrationState(Utf8JsonWriter writer, string name, HistoryOrchestrationState state)
    {
        writer.WritePropertyName(name);
        writer.WriteStartObject();
        writer.WriteString("instanceId", state.InstanceId);
        writer.WriteString("name", state.Name);
        WriteOptionalString(writer, "version", state.Version);
        writer.WriteString("status", state.Status.ToString());
        writer.WriteString("created", state.CreatedTime.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteString("updated", state.LastUpdatedTime.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        WriteOptionalTimestamp(writer, "scheduledStart", state.ScheduledStartTime);
        WriteOptionalString(writer, "input", state.Input);
        WriteOptionalString(writer, "output", state.Output);
        WriteOptionalString(writer, "customStatus", state.CustomStatus);
        WriteFailureDetails(writer, "failure", state.FailureDetails);
        WriteTags(writer, "tags", state.Tags);
        writer.WriteEndObject();
    }

    static HistoryOrchestrationState ReadHistoryOrchestrationState(JsonElement obj)
    {
        return new HistoryOrchestrationState(
            InstanceId: obj.GetProperty("instanceId").GetString() ?? string.Empty,
            Name: obj.GetProperty("name").GetString() ?? string.Empty,
            Version: GetOptionalString(obj, "version"),
            Status: Enum.Parse<OrchestrationRuntimeStatus>(obj.GetProperty("status").GetString()!),
            CreatedTime: ReadTimestamp(obj.GetProperty("created")),
            LastUpdatedTime: ReadTimestamp(obj.GetProperty("updated")),
            ScheduledStartTime: GetOptionalTimestamp(obj, "scheduledStart"),
            Input: GetOptionalString(obj, "input"),
            Output: GetOptionalString(obj, "output"),
            CustomStatus: GetOptionalString(obj, "customStatus"),
            FailureDetails: ReadFailureDetails(obj, "failure"),
            Tags: ReadTags(obj, "tags"));
    }

    static string? GetOptionalString(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    static bool GetOptionalBool(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out JsonElement prop)
            && (prop.ValueKind == JsonValueKind.True || (prop.ValueKind == JsonValueKind.False && false));
    }

    static DateTimeOffset ReadTimestamp(JsonElement el)
    {
        return DateTimeOffset.Parse(el.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    internal static ReadOnlyMemory<byte> SerializeHubConfig(HubConfigPayload config)
    {
        ArrayBufferWriter<byte> buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", config.SchemaVersion);
            writer.WriteNumber("partitionCount", config.PartitionCount);
            writer.WriteString("createdAtUtc", config.CreatedAtUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    internal static HubConfigPayload DeserializeHubConfig(ReadOnlyMemory<byte> data)
    {
        using JsonDocument doc = JsonDocument.Parse(data);
        JsonElement root = doc.RootElement;
        int schemaVersion = root.TryGetProperty("schemaVersion", out JsonElement sv) ? sv.GetInt32() : 1;
        int partitionCount = root.GetProperty("partitionCount").GetInt32();
        DateTimeOffset createdAt = root.TryGetProperty("createdAtUtc", out JsonElement ts) && ts.ValueKind == JsonValueKind.String
            ? DateTimeOffset.Parse(ts.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : default;
        return new HubConfigPayload(schemaVersion, partitionCount, createdAt);
    }

    internal static ReadOnlyMemory<byte> SerializeInboxMessage(InboxMessagePayload payload)
    {
        ArrayBufferWriter<byte> buffer = new(512);
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("messageId", payload.MessageId);
            writer.WriteString("kind", payload.Kind);
            writer.WriteString("targetInstanceId", payload.TargetInstanceId);
            WriteOptionalString(writer, "targetExecutionId", payload.TargetExecutionId);
            WriteOptionalString(writer, "senderKey", payload.SenderKey);
            if (payload.SenderSequence > 0)
            {
                writer.WriteNumber("senderSeq", payload.SenderSequence);
            }

            if (payload.Recursive)
            {
                writer.WriteBoolean("recursive", true);
            }

            if (payload.Event is not null)
            {
                writer.WritePropertyName("event");
                WriteHistoryEvent(writer, payload.Event);
            }

            if (payload.StartEvent is not null)
            {
                writer.WritePropertyName("startEvent");
                WriteHistoryEvent(writer, payload.StartEvent);
            }

            if (payload.DedupeStatuses is not null)
            {
                writer.WritePropertyName("dedupeStatuses");
                writer.WriteStartArray();
                foreach (OrchestrationRuntimeStatus status in payload.DedupeStatuses)
                {
                    writer.WriteStringValue(status.ToString());
                }

                writer.WriteEndArray();
            }

            if (payload.LockSet is { Count: > 0 })
            {
                writer.WritePropertyName("lockSet");
                writer.WriteStartArray();
                foreach (string target in payload.LockSet)
                {
                    writer.WriteStringValue(target);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    internal static InboxMessagePayload? DeserializeInboxMessage(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty || IsWhitespaceOnly(data.Span))
        {
            return null;
        }

        using JsonDocument doc = JsonDocument.Parse(data);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Inbox message payload must be a JSON object.");
        }

        // U15: Translate missing/invalid required properties into InvalidDataException so malformed blobs are quarantined cleanly.
        if (!root.TryGetProperty("messageId", out JsonElement msgIdEl) || msgIdEl.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("kind", out JsonElement kindEl) || kindEl.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("targetInstanceId", out JsonElement targetEl) || targetEl.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("Inbox message JSON is missing required 'messageId', 'kind', or 'targetInstanceId' string properties.");
        }

        string messageId = msgIdEl.GetString() ?? string.Empty;
        string kind = kindEl.GetString() ?? string.Empty;
        string targetInstanceId = targetEl.GetString() ?? string.Empty;
        if (string.IsNullOrEmpty(messageId) || string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(targetInstanceId))
        {
            throw new InvalidDataException("Inbox message JSON has empty 'messageId', 'kind', or 'targetInstanceId'.");
        }

        string? targetExecutionId = GetOptionalString(root, "targetExecutionId");
        string? senderKey = GetOptionalString(root, "senderKey");
        long senderSequence = root.TryGetProperty("senderSeq", out JsonElement seqEl) && seqEl.ValueKind == JsonValueKind.Number
            ? seqEl.GetInt64()
            : 0;
        bool recursive = GetOptionalBool(root, "recursive");

        // V08: Translate nested missing/malformed JSON field errors into InvalidDataException so malformed blobs are quarantined cleanly.
        HistoryEvent? ev;
        ExecutionStartedEvent? startEv;
        try
        {
            ev = root.TryGetProperty("event", out JsonElement evEl) && evEl.ValueKind == JsonValueKind.Object
                ? ReadHistoryEvent(evEl)
                : null;
            startEv = root.TryGetProperty("startEvent", out JsonElement startEl) && startEl.ValueKind == JsonValueKind.Object
                ? ReadHistoryEvent(startEl) as ExecutionStartedEvent
                : null;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("Inbox message contains a malformed nested history event.", ex);
        }

        if (!MessageKinds.IsKnown(kind))
        {
            throw new UnknownInboxMessageKindException($"Unknown inbox message kind '{kind}'.");
        }

        // V08: Reject malformed envelopes missing their required kind-specific payload instead of silently dropping them.
        if (string.Equals(kind, MessageKinds.StartOrchestration, StringComparison.Ordinal))
        {
            if (startEv is null)
            {
                throw new InvalidDataException("StartOrchestration inbox message is missing a valid 'startEvent' object.");
            }
        }
        else
        {
            if (ev is null)
            {
                throw new InvalidDataException($"Inbox message of kind '{kind}' is missing a valid 'event' object.");
            }
        }

        List<OrchestrationRuntimeStatus>? dedupeStatuses = ReadDedupeStatuses(root);
        List<string>? lockSet = ReadStringArray(root, "lockSet");

        return new InboxMessagePayload(
            messageId,
            kind,
            targetInstanceId,
            targetExecutionId,
            ev,
            startEv,
            recursive,
            dedupeStatuses,
            senderKey,
            senderSequence,
            lockSet);
    }

    internal static void WriteOutboxMessage(Utf8JsonWriter writer, OutboxMessageRecord msg)
    {
        writer.WriteStartObject();
        writer.WriteString("messageId", msg.MessageId);
        writer.WriteString("kind", msg.Kind);
        writer.WriteString("targetInstanceId", msg.TargetInstanceId);
        WriteOptionalString(writer, "targetExecutionId", msg.TargetExecutionId);
        WriteOptionalString(writer, "senderKey", msg.SenderKey);
        if (msg.SenderSequence > 0)
        {
            writer.WriteNumber("senderSeq", msg.SenderSequence);
        }

        if (msg.SourceEpoch > 0)
        {
            writer.WriteNumber("sourceEpoch", msg.SourceEpoch);
        }

        if (msg.Recursive)
        {
            writer.WriteBoolean("recursive", true);
        }

        if (msg.Event is not null)
        {
            writer.WritePropertyName("event");
            WriteHistoryEvent(writer, msg.Event);
        }

        if (msg.StartEvent is not null)
        {
            writer.WritePropertyName("startEvent");
            WriteHistoryEvent(writer, msg.StartEvent);
        }

        if (msg.LockSet is { Count: > 0 })
        {
            writer.WritePropertyName("lockSet");
            writer.WriteStartArray();
            foreach (string target in msg.LockSet)
            {
                writer.WriteStringValue(target);
            }

            writer.WriteEndArray();
        }

        if (msg.DedupeStatuses is not null)
        {
            writer.WritePropertyName("dedupeStatuses");
            writer.WriteStartArray();
            foreach (OrchestrationRuntimeStatus status in msg.DedupeStatuses)
            {
                writer.WriteStringValue(status.ToString());
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    internal static OutboxMessageRecord ReadOutboxMessage(JsonElement el)
    {
        string messageId = el.GetProperty("messageId").GetString() ?? string.Empty;
        string kind = el.GetProperty("kind").GetString() ?? string.Empty;
        string targetInstanceId = el.GetProperty("targetInstanceId").GetString() ?? string.Empty;
        string? targetExecutionId = GetOptionalString(el, "targetExecutionId");
        string? senderKey = GetOptionalString(el, "senderKey");
        long senderSequence = el.TryGetProperty("senderSeq", out JsonElement seqEl) && seqEl.ValueKind == JsonValueKind.Number
            ? seqEl.GetInt64()
            : 0;
        long sourceEpoch = el.TryGetProperty("sourceEpoch", out JsonElement epEl) && epEl.ValueKind == JsonValueKind.Number
            ? epEl.GetInt64()
            : 0;
        bool recursive = GetOptionalBool(el, "recursive");

        HistoryEvent? ev = el.TryGetProperty("event", out JsonElement evEl) && evEl.ValueKind == JsonValueKind.Object
            ? ReadHistoryEvent(evEl)
            : null;
        ExecutionStartedEvent? startEv = el.TryGetProperty("startEvent", out JsonElement startEl) && startEl.ValueKind == JsonValueKind.Object
            ? ReadHistoryEvent(startEl) as ExecutionStartedEvent
            : null;
        List<string>? lockSet = ReadStringArray(el, "lockSet");
        List<OrchestrationRuntimeStatus>? dedupeStatuses = ReadDedupeStatuses(el);

        return new OutboxMessageRecord(messageId, kind, targetInstanceId, targetExecutionId, ev, startEv, recursive)
        {
            SenderKey = senderKey,
            SenderSequence = senderSequence,
            LockSet = lockSet,
            DedupeStatuses = dedupeStatuses,
            SourceEpoch = sourceEpoch,
        };
    }

    static List<string>? ReadStringArray(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> list = new(arr.GetArrayLength());
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
            {
                list.Add(s);
            }
        }

        return list;
    }

    static List<OrchestrationRuntimeStatus>? ReadDedupeStatuses(JsonElement root)
    {
        if (!root.TryGetProperty("dedupeStatuses", out JsonElement dedupeEl) || dedupeEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<OrchestrationRuntimeStatus> dedupeStatuses = new(dedupeEl.GetArrayLength());
        foreach (JsonElement item in dedupeEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && Enum.TryParse(item.GetString(), ignoreCase: true, out OrchestrationRuntimeStatus parsed))
            {
                dedupeStatuses.Add(parsed);
            }
        }

        return dedupeStatuses;
    }

    static DateTimeOffset? GetOptionalTimestamp(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? ReadTimestamp(prop)
            : null;
    }
}

internal sealed class UnknownInboxMessageKindException(string message) : Exception(message);

/// <summary>
/// Internal payload persisted inside <c>active/pNNN/{encodedInstanceId}/{encodedExecutionId}</c> marker blobs for
/// crash-safe pending starts, scheduled future starts, and <c>ContinueAsNew</c> generation transitions.
/// </summary>
internal sealed record ActiveMarkerPayload(
    string ExecutionId,
    ExecutionStartedEvent? PendingStart = null,
    IReadOnlyList<HistoryEvent>? CarryoverEvents = null,
    IReadOnlyList<string>? RecentProcessedMessageIds = null,
    IReadOnlyList<OutboxMessageRecord>? PendingOutbox = null);

internal sealed record HubConfigPayload(
    int SchemaVersion,
    int PartitionCount,
    DateTimeOffset CreatedAtUtc);

internal sealed record InboxMessagePayload(
    string MessageId,
    string Kind,
    string TargetInstanceId,
    string? TargetExecutionId = null,
    HistoryEvent? Event = null,
    ExecutionStartedEvent? StartEvent = null,
    bool Recursive = false,
    IReadOnlyList<OrchestrationRuntimeStatus>? DedupeStatuses = null,
    string? SenderKey = null,
    long SenderSequence = 0,
    IReadOnlyList<string>? LockSet = null);

internal static class MessageKinds
{
    public const string StartOrchestration = "start";
    public const string RaiseEvent = "event";
    public const string Terminate = "terminate";
    public const string Suspend = "suspend";
    public const string Resume = "resume";
    public const string SubOrchestrationCompletion = "sub-completed";
    public const string EntitySignal = "entity-signal";
    public const string EntityCall = "entity-call";
    public const string EntityLockRequest = "entity-lock-request";
    public const string EntityUnlock = "entity-unlock";
    public const string EntityCallResponse = "entity-call-response";
    public const string EntityLockGranted = "entity-lock-granted";

    public static bool IsKnown(string kind)
        => kind is StartOrchestration
            or RaiseEvent
            or Terminate
            or Suspend
            or Resume
            or SubOrchestrationCompletion
            or EntitySignal
            or EntityCall
            or EntityLockRequest
            or EntityUnlock
            or EntityCallResponse
            or EntityLockGranted;

    public static bool IsEntityTargetKind(string kind)
        => kind is EntitySignal
            or EntityCall
            or EntityLockRequest
            or EntityUnlock;
}
