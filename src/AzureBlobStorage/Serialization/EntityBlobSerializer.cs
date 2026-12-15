// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Microsoft.DurableTask.History;

namespace Microsoft.DurableTask.AzureBlobStorage.Serialization;

/// <summary>
/// Serializes and deserializes durable entity snapshot blobs (<c>entities/@name@key.json</c>)
/// and per-entity Append Blob backlog records (<c>backlog/pNNN/@name@key/sNNNNNN.jsonl</c>).
/// </summary>
internal static class EntityBlobSerializer
{
    static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false,
    };

    public static ReadOnlyMemory<byte> SerializeSnapshot(EntitySnapshotPayload snapshot)
    {
        ArrayBufferWriter<byte> buffer = new(512);
        using (Utf8JsonWriter writer = new(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", snapshot.SchemaVersion);
            writer.WriteString("entityId", snapshot.EntityId);
            if (snapshot.State is not null)
            {
                writer.WriteString("state", snapshot.State);
            }

            writer.WriteString("lastModifiedUtc", snapshot.LastModifiedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(snapshot.CommitId))
            {
                writer.WriteString("commitId", snapshot.CommitId);
            }

            if (snapshot.Lock is { } lockState)
            {
                writer.WritePropertyName("lock");
                writer.WriteStartObject();
                writer.WriteString("criticalSectionId", lockState.CriticalSectionId);
                writer.WriteString("ownerInstanceId", lockState.OwnerInstanceId);
                if (!string.IsNullOrEmpty(lockState.OwnerExecutionId))
                {
                    writer.WriteString("ownerExecutionId", lockState.OwnerExecutionId);
                }

                writer.WriteEndObject();
            }

            if (snapshot.OutboxSequence > 0)
            {
                writer.WriteNumber("outboxSeq", snapshot.OutboxSequence);
            }

            if (snapshot.LastOutboxTimestampUtc != default)
            {
                writer.WriteString("lastOutboxTs", snapshot.LastOutboxTimestampUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            }

            if (snapshot.HasBacklog)
            {
                writer.WriteBoolean("hasBacklog", true);
            }

            if (snapshot.BacklogSegment > 0)
            {
                writer.WriteNumber("backlogSegment", snapshot.BacklogSegment);
            }

            if (snapshot.BacklogConsumedOffset > 0)
            {
                writer.WriteNumber("backlogOffset", snapshot.BacklogConsumedOffset);
            }

            if (snapshot.BacklogCount > 0)
            {
                writer.WriteNumber("backlogCount", snapshot.BacklogCount);
            }

            if (snapshot.Outbox is { Count: > 0 })
            {
                writer.WritePropertyName("outbox");
                writer.WriteStartArray();
                foreach (OutboxMessageRecord msg in snapshot.Outbox)
                {
                    NdjsonHistoryLogSerializer.WriteOutboxMessage(writer, msg);
                }

                writer.WriteEndArray();
            }

            if (snapshot.SenderWatermarks is { Count: > 0 })
            {
                writer.WritePropertyName("senderWatermarks");
                writer.WriteStartObject();
                foreach (KeyValuePair<string, SenderWatermark> pair in snapshot.SenderWatermarks)
                {
                    writer.WritePropertyName(pair.Key);
                    writer.WriteStartObject();
                    writer.WriteNumber("seq", pair.Value.LastSequence);
                    writer.WriteString("ts", pair.Value.LastSeenUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            if (snapshot.ClientProcessedMsgIds is { Count: > 0 })
            {
                writer.WritePropertyName("clientMsgIds");
                writer.WriteStartObject();
                foreach (KeyValuePair<string, DateTimeOffset> pair in snapshot.ClientProcessedMsgIds)
                {
                    writer.WriteString(pair.Key, pair.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                }

                writer.WriteEndObject();
            }

            if (snapshot.UnlockTombstones is { Count: > 0 })
            {
                writer.WritePropertyName("unlockTombstones");
                writer.WriteStartObject();
                foreach (KeyValuePair<string, DateTimeOffset> pair in snapshot.UnlockTombstones)
                {
                    writer.WriteString(pair.Key, pair.Value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenMemory;
    }

    public static EntitySnapshotPayload DeserializeSnapshot(ReadOnlyMemory<byte> data)
    {
        using JsonDocument doc = JsonDocument.Parse(data);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Entity snapshot payload must be a JSON object.");
        }

        int schemaVersion = root.TryGetProperty("schemaVersion", out JsonElement sv) && sv.ValueKind == JsonValueKind.Number
            ? sv.GetInt32()
            : 1;
        string entityId = GetOptionalString(root, "entityId") ?? string.Empty;
        string? state = GetOptionalString(root, "state");
        DateTimeOffset lastModifiedUtc = GetOptionalTimestamp(root, "lastModifiedUtc") ?? default;
        string? commitId = GetOptionalString(root, "commitId");

        EntityLockState? lockState = null;
        if (root.TryGetProperty("lock", out JsonElement lockEl) && lockEl.ValueKind == JsonValueKind.Object)
        {
            string csId = GetOptionalString(lockEl, "criticalSectionId") ?? string.Empty;
            string ownerId = GetOptionalString(lockEl, "ownerInstanceId") ?? string.Empty;
            string? ownerExecId = GetOptionalString(lockEl, "ownerExecutionId");
            if (!string.IsNullOrEmpty(csId) && !string.IsNullOrEmpty(ownerId))
            {
                lockState = new EntityLockState(csId, ownerId, ownerExecId);
            }
        }

        long outboxSeq = root.TryGetProperty("outboxSeq", out JsonElement oSeqEl) && oSeqEl.ValueKind == JsonValueKind.Number
            ? oSeqEl.GetInt64()
            : 0;
        DateTimeOffset lastOutboxTs = GetOptionalTimestamp(root, "lastOutboxTs") ?? default;
        bool hasBacklog = root.TryGetProperty("hasBacklog", out JsonElement hbEl) && hbEl.ValueKind == JsonValueKind.True;
        int backlogSegment = root.TryGetProperty("backlogSegment", out JsonElement segEl) && segEl.ValueKind == JsonValueKind.Number
            ? segEl.GetInt32()
            : 0;
        long backlogOffset = root.TryGetProperty("backlogOffset", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.Number
            ? offEl.GetInt64()
            : 0;
        int backlogCount = root.TryGetProperty("backlogCount", out JsonElement cntEl) && cntEl.ValueKind == JsonValueKind.Number
            ? cntEl.GetInt32()
            : 0;

        List<OutboxMessageRecord> outbox = [];
        if (root.TryGetProperty("outbox", out JsonElement outboxEl) && outboxEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in outboxEl.EnumerateArray())
            {
                outbox.Add(NdjsonHistoryLogSerializer.ReadOutboxMessage(item));
            }
        }

        Dictionary<string, SenderWatermark> watermarks = new(StringComparer.Ordinal);
        if (root.TryGetProperty("senderWatermarks", out JsonElement wmEl) && wmEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in wmEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    long seq = prop.Value.TryGetProperty("seq", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Number
                        ? sEl.GetInt64()
                        : 0;
                    DateTimeOffset ts = GetOptionalTimestamp(prop.Value, "ts") ?? default;
                    if (seq > 0)
                    {
                        watermarks[prop.Name] = new SenderWatermark(seq, ts);
                    }
                }
            }
        }

        Dictionary<string, DateTimeOffset> clientIds = new(StringComparer.Ordinal);
        if (root.TryGetProperty("clientMsgIds", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in cEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(prop.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset ts))
                {
                    clientIds[prop.Name] = ts;
                }
            }
        }

        Dictionary<string, DateTimeOffset> tombstones = new(StringComparer.Ordinal);
        if (root.TryGetProperty("unlockTombstones", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in tEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(prop.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset ts))
                {
                    tombstones[prop.Name] = ts;
                }
            }
        }

        return new EntitySnapshotPayload(
            SchemaVersion: schemaVersion,
            EntityId: entityId,
            State: state,
            LastModifiedUtc: lastModifiedUtc,
            CommitId: commitId,
            Lock: lockState,
            OutboxSequence: outboxSeq,
            LastOutboxTimestampUtc: lastOutboxTs,
            HasBacklog: hasBacklog,
            BacklogSegment: backlogSegment,
            BacklogConsumedOffset: backlogOffset,
            BacklogCount: backlogCount,
            Outbox: outbox,
            SenderWatermarks: watermarks,
            ClientProcessedMsgIds: clientIds,
            UnlockTombstones: tombstones);
    }

    public static ReadOnlyMemory<byte> SerializeBacklogLines(IReadOnlyList<InboxMessagePayload> messages)
    {
        ArrayBufferWriter<byte> buffer = new(Math.Max(256, messages.Count * 128));
        foreach (InboxMessagePayload msg in messages)
        {
            ReadOnlyMemory<byte> encoded = NdjsonHistoryLogSerializer.SerializeInboxMessage(msg);
            Span<byte> dest = buffer.GetSpan(encoded.Length + 1);
            encoded.Span.CopyTo(dest);
            dest[encoded.Length] = (byte)'\n';
            buffer.Advance(encoded.Length + 1);
        }

        return buffer.WrittenMemory;
    }

    public static List<(InboxMessagePayload Message, long EndRelativeOffset)> DeserializeBacklogLines(
        ReadOnlyMemory<byte> data,
        out long consumedCleanBytes)
    {
        List<(InboxMessagePayload, long)> items = [];
        consumedCleanBytes = 0;
        if (data.IsEmpty)
        {
            return items;
        }

        ReadOnlySpan<byte> remaining = data.Span;
        int offset = 0;

        while (remaining.Length > 0)
        {
            int newlineIndex = remaining.IndexOf((byte)'\n');
            if (newlineIndex < 0)
            {
                // Incomplete trailing line from a crashed multi-chunk append; stop before it.
                break;
            }

            ReadOnlyMemory<byte> line = data.Slice(offset, newlineIndex);
            int nextOffset = offset + newlineIndex + 1;
            consumedCleanBytes = nextOffset;

            if (line.Length > 0)
            {
                try
                {
                    InboxMessagePayload? parsed = NdjsonHistoryLogSerializer.DeserializeInboxMessage(line);
                    if (parsed is not null)
                    {
                        items.Add((parsed, nextOffset));
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException)
                {
                    // Skip aborted/corrupt trailing line safely.
                }
            }

            offset = nextOffset;
            remaining = data.Span[offset..];
        }

        return items;
    }

    static string? GetOptionalString(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    static DateTimeOffset? GetOptionalTimestamp(JsonElement el, string name)
    {
        return el.TryGetProperty(name, out JsonElement prop)
            && prop.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset ts)
                ? ts
                : null;
    }
}

internal sealed record EntityLockState(
    string CriticalSectionId,
    string OwnerInstanceId,
    string? OwnerExecutionId);

internal sealed record SenderWatermark(
    long LastSequence,
    DateTimeOffset LastSeenUtc);

internal sealed record EntitySnapshotPayload(
    int SchemaVersion,
    string EntityId,
    string? State,
    DateTimeOffset LastModifiedUtc,
    string? CommitId,
    EntityLockState? Lock,
    long OutboxSequence,
    DateTimeOffset LastOutboxTimestampUtc,
    bool HasBacklog,
    int BacklogSegment,
    long BacklogConsumedOffset,
    int BacklogCount,
    IReadOnlyList<OutboxMessageRecord> Outbox,
    IReadOnlyDictionary<string, SenderWatermark> SenderWatermarks,
    IReadOnlyDictionary<string, DateTimeOffset> ClientProcessedMsgIds,
    IReadOnlyDictionary<string, DateTimeOffset> UnlockTombstones);
