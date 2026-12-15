// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Entities;

namespace Microsoft.DurableTask.AzureBlobStorage.Storage;

/// <summary>
/// Internal abstraction over Azure Blob Storage operations for partitioned orchestration append blobs,
/// active markers, inbox messages, blob metadata queries, ETag fencing, and partition leases.
/// </summary>
internal interface IOrchestrationBlobStore
{
    /// <summary>
    /// Ensures the backing blob container exists.
    /// </summary>
    Task EnsureContainerExistsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Creates or resets an append blob at 0 bytes with initial metadata, fenced by optional ETag or If-None-Match.
    /// </summary>
    Task<BlobWriteResult> CreateAppendBlobAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? expectedETag,
        bool ifNoneMatch,
        CancellationToken cancellationToken,
        string? contentType = null);

    /// <summary>
    /// Appends bytes to an append blob under an ETag and exact append-position guard,
    /// automatically chunking payloads larger than <paramref name="maxBlockSizeBytes"/>.
    /// </summary>
    Task<BlobWriteResult> AppendBytesAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        string expectedETag,
        long expectedAppendOffset,
        int maxBlockSizeBytes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Replaces blob metadata on an existing blob, fenced by an optional lease ID or ETag.
    /// </summary>
    Task<string> SetMetadataAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        string? expectedETag,
        CancellationToken cancellationToken);

    /// <summary>
    /// Downloads a blob's bytes, metadata, ETag, and committed block count, or returns <c>null</c> if not found.
    /// Throws <see cref="InvalidDataException"/> if the blob exceeds <paramref name="maxBytes"/>.
    /// </summary>
    Task<BlobDownloadData?> DownloadAsync(
        string blobName,
        long? maxBytes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Downloads a blob's bytes starting at <paramref name="offset"/>, or returns <c>null</c> if not found.
    /// If <paramref name="offset"/> is at or beyond the blob's current length, returns empty bytes with current metadata and ETag.
    /// </summary>
    Task<BlobDownloadData?> DownloadRangeAsync(
        string blobName,
        long offset,
        long? maxBytes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads a blob's metadata, byte length, ETag, and committed block count without downloading its body.
    /// </summary>
    Task<BlobPropertiesData?> GetPropertiesAsync(string blobName, CancellationToken cancellationToken);

    /// <summary>
    /// Uploads (creates or overwrites) a block blob. When <paramref name="ifNoneMatch"/> is <c>true</c>,
    /// throws <see cref="BlobAlreadyExistsException"/> if the blob already exists. When <paramref name="expectedETag"/>
    /// is specified, throws <see cref="BlobLeaseFencedException"/> if the ETag does not match.
    /// </summary>
    Task<string> UploadBlockBlobAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        IDictionary<string, string>? metadata,
        bool ifNoneMatch,
        CancellationToken cancellationToken,
        string? expectedETag = null,
        string? contentType = null);

    /// <summary>
    /// Deletes a blob if it exists, optionally fenced by a lease ID or ETag.
    /// </summary>
    Task<bool> DeleteBlobIfExistsAsync(
        string blobName,
        string? leaseId,
        string? expectedETag,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists blobs matching <paramref name="prefix"/>.
    /// </summary>
    IAsyncEnumerable<BlobListItemData> ListBlobsAsync(
        string prefix,
        bool includeMetadata,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists a single page of blobs matching <paramref name="prefix"/> using a storage continuation token.
    /// </summary>
    Task<BlobListPageData> ListBlobsPageAsync(
        string prefix,
        bool includeMetadata,
        string? continuationToken,
        int? pageSizeHint,
        CancellationToken cancellationToken);

    /// <summary>
    /// Attempts to acquire an exclusive lease on a blob. Returns the acquired lease ID, or <c>null</c>
    /// if the blob is currently leased by another holder or does not exist.
    /// </summary>
    Task<string?> TryAcquireLeaseAsync(
        string blobName,
        TimeSpan duration,
        string? proposedLeaseId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Renews an active lease. Returns <c>false</c> if the lease was lost or the blob no longer exists.
    /// </summary>
    Task<bool> RenewLeaseAsync(string blobName, string leaseId, CancellationToken cancellationToken);

    /// <summary>
    /// Releases an active lease. Ignores already-expired or missing-blob errors.
    /// </summary>
    Task ReleaseLeaseAsync(string blobName, string leaseId, CancellationToken cancellationToken);
}

internal sealed record BlobWriteResult(
    string ETag,
    long ContentLength,
    int CommittedBlockCount);

internal sealed record BlobDownloadData(
    ReadOnlyMemory<byte> Content,
    IReadOnlyDictionary<string, string> Metadata,
    long ContentLength,
    string ETag,
    int CommittedBlockCount);

internal sealed record BlobPropertiesData(
    IReadOnlyDictionary<string, string> Metadata,
    long ContentLength,
    string ETag,
    int CommittedBlockCount);

internal sealed record BlobListItemData(
    string Name,
    IReadOnlyDictionary<string, string> Metadata,
    bool IsLeased = false,
    string? ETag = null);

internal sealed record BlobListPageData(
    IReadOnlyList<BlobListItemData> Items,
    string? ContinuationToken);

internal sealed class BlobAlreadyExistsException(string message, Exception? inner = null)
    : Exception(message, inner);

internal sealed class BlobLeaseFencedException(string message, Exception? inner = null)
    : Exception(message, inner);

internal sealed class BlobThrottledException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// Helpers for blob paths and ASCII-safe Azure Blob metadata encoding for orchestration instances.
/// </summary>
internal static class BlobNaming
{
    public const string HubConfigBlobName = "hub.json";
    public const string PartitionsPrefix = "partitions/";
    public const string InstancesPrefix = "instances/";
    public const string EntitiesPrefix = "entities/";
    public const string EntityBacklogPrefix = "backlog/";
    public const string EntityTimersPrefix = "timers/";
    public const string ActivePrefix = "active/";
    public const string InboxPrefix = "inbox/";

    const string EntityFileExtension = ".json";
    const string EntityActiveMarkerSuffix = "/entity";

    const int MaxEncodedTagsMetadataLength = 2048;
    // Leave headroom below Azure Blob Storage's 8,192-byte metadata limit for header framing
    // and longest status transition ("Terminated").
    const int MaxTotalMetadataBytes = 7400;

    /// <summary>
    /// Deterministically maps an <paramref name="instanceId"/> to a partition index in <c>[0, partitionCount)</c>
    /// using 32-bit FNV-1a over UTF-8 bytes so routing is stable across processes and platforms.
    /// </summary>
    public static int GetPartitionId(string instanceId, int partitionCount)
    {
        if (partitionCount <= 1)
        {
            return 0;
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(instanceId);
        uint hash = 2166136261u;
        for (int i = 0; i < utf8.Length; i++)
        {
            hash ^= utf8[i];
            hash *= 16777619u;
        }

        return (int)(hash % (uint)partitionCount);
    }

    public static string PartitionBlobName(int partitionId) => $"{PartitionsPrefix}p{partitionId:D3}";

    public static string PartitionActivePrefix(int partitionId) => $"{ActivePrefix}p{partitionId:D3}/";

    public static string PartitionInboxPrefix(int partitionId) => $"{InboxPrefix}p{partitionId:D3}/";

    public static string PartitionTimersPrefix(int partitionId) => $"{EntityTimersPrefix}p{partitionId:D3}/";

    public static string EncodeEntitySegment(EntityInstanceId entityId)
        => $"@{EncodeCore(entityId.Name, escapeTrailingDot: false)}@{EncodeInstanceId(entityId.Key)}";

    public static bool TryDecodeEntitySegment(string segment, out EntityInstanceId entityId)
    {
        entityId = default;
        if (string.IsNullOrEmpty(segment) || segment[0] != '@')
        {
            return false;
        }

        int secondAt = segment.IndexOf('@', 1);
        if (secondAt <= 1)
        {
            return false;
        }

        try
        {
            string name = Uri.UnescapeDataString(segment[1..secondAt]);
            string key = Uri.UnescapeDataString(segment[(secondAt + 1)..]);
            if (string.IsNullOrEmpty(name) || name.Contains('@'))
            {
                return false;
            }

            entityId = new EntityInstanceId(name, key);
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string EntityBlobName(EntityInstanceId entityId)
        => $"{EntitiesPrefix}{EncodeEntitySegment(entityId)}{EntityFileExtension}";

    public static bool TryParseEntityBlobName(string blobName, out EntityInstanceId entityId)
    {
        entityId = default;
        if (!blobName.StartsWith(EntitiesPrefix, StringComparison.Ordinal)
            || !blobName.EndsWith(EntityFileExtension, StringComparison.Ordinal)
            || blobName.Length <= EntitiesPrefix.Length + EntityFileExtension.Length)
        {
            return false;
        }

        string segment = blobName[EntitiesPrefix.Length..^EntityFileExtension.Length];
        return TryDecodeEntitySegment(segment, out entityId);
    }

    public static string EntityActiveBlobName(int partitionId, EntityInstanceId entityId)
        => $"{ActivePrefix}p{partitionId:D3}/{EncodeEntitySegment(entityId)}{EntityActiveMarkerSuffix}";

    public static bool TryParseEntityActiveMarkerPath(
        string blobName,
        int expectedPartitionId,
        out EntityInstanceId entityId)
    {
        entityId = default;
        string prefix = PartitionActivePrefix(expectedPartitionId);
        if (!blobName.StartsWith(prefix, StringComparison.Ordinal)
            || !blobName.EndsWith(EntityActiveMarkerSuffix, StringComparison.Ordinal)
            || blobName.Length <= prefix.Length + EntityActiveMarkerSuffix.Length)
        {
            return false;
        }

        string segment = blobName[prefix.Length..^EntityActiveMarkerSuffix.Length];
        return segment.Length > 0 && segment[0] == '@' && TryDecodeEntitySegment(segment, out entityId);
    }

    public static string EntityBacklogBlobName(int partitionId, EntityInstanceId entityId, int segmentNo)
        => $"{EntityBacklogPrefix}p{partitionId:D3}/{EncodeEntitySegment(entityId)}/s{segmentNo:D6}.jsonl";

    public static string EntityTimerBlobName(int partitionId, DateTimeOffset dueTimeUtc, string messageId)
        => $"{EntityTimersPrefix}p{partitionId:D3}/{dueTimeUtc.UtcTicks:D19}-{EncodeInstanceId(messageId)}";

    public static bool TryParseEntityTimerBlobPath(string blobName, out int partitionId, out long dueTicks)
    {
        partitionId = -1;
        dueTicks = 0;
        if (!TryParsePartitionedPath(blobName, EntityTimersPrefix, out partitionId, out string remainder))
        {
            return false;
        }

        int dash = remainder.IndexOf('-');
        if (dash <= 0)
        {
            return false;
        }

        return long.TryParse(remainder.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out dueTicks);
    }

    public static bool TryParseEntityTimerBlobDueTicks(string blobName, int expectedPartitionId, out long dueTicks)
    {
        if (TryParseEntityTimerBlobPath(blobName, out int actualPart, out dueTicks) && actualPart == expectedPartitionId)
        {
            return true;
        }

        dueTicks = 0;
        return false;
    }

    public static void ValidateEntityId(EntityInstanceId entityId)
    {
        if (string.IsNullOrEmpty(entityId.Name))
        {
            throw new ArgumentException("Entity name must not be null or empty.", nameof(entityId));
        }

        ValidateUtf16Surrogates(entityId.Name, nameof(entityId));
        ValidateUtf16Surrogates(entityId.Key, nameof(entityId));

        const int AzureMaxBlobNameLength = 1024;
        string backlogPath = EntityBacklogBlobName(255, entityId, 999999);
        string activePath = EntityActiveBlobName(255, entityId);
        if (backlogPath.Length > AzureMaxBlobNameLength || activePath.Length > AzureMaxBlobNameLength)
        {
            throw new ArgumentException(
                $"Encoded entity ID '{entityId}' exceeds Azure Blob Storage's maximum supported blob path length.",
                nameof(entityId));
        }
    }

    public static string EntityPrefixFilter(string? instanceIdStartsWith)
    {
        if (string.IsNullOrEmpty(instanceIdStartsWith) || instanceIdStartsWith == "@")
        {
            return EntitiesPrefix;
        }

        string normalized = instanceIdStartsWith[0] == '@' ? instanceIdStartsWith : $"@{instanceIdStartsWith}";
        int secondAt = normalized.IndexOf('@', 1);
        if (secondAt < 0)
        {
            string namePrefix = TrimTrailingHighSurrogate(normalized[1..].ToLowerInvariant());
            return $"{EntitiesPrefix}@{EncodeCore(namePrefix, escapeTrailingDot: false)}";
        }

        string namePart = normalized[1..secondAt].ToLowerInvariant();
        string keyPrefix = TrimTrailingHighSurrogate(normalized[(secondAt + 1)..].TrimEnd('.'));
        return $"{EntitiesPrefix}@{EncodeCore(namePart, escapeTrailingDot: false)}@{EncodeCore(keyPrefix, escapeTrailingDot: false)}";
    }

    static string TrimTrailingHighSurrogate(string value)
    {
        return value.Length > 0 && char.IsHighSurrogate(value[^1])
            ? value[..^1]
            : value;
    }

    static void ValidateUtf16Surrogates(string value, string paramName)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    throw new ArgumentException("Identifier contains an unpaired UTF-16 surrogate character.", paramName);
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw new ArgumentException("Identifier contains an unpaired UTF-16 surrogate character.", paramName);
            }
        }
    }

    /// <summary>
    /// Builds a per-execution active marker path (<c>active/pNNN/{encodedInstanceId}/{encodedExecutionId}</c>)
    /// so concurrent creations, terminal cleanups, and ContinueAsNew generations never clobber each other's markers.
    /// </summary>
    public static string ActiveBlobName(int partitionId, string instanceId, string executionId)
        => $"{ActivePrefix}p{partitionId:D3}/{EncodeInstanceId(instanceId)}/{EncodeInstanceId(executionId)}";

    /// <summary>
    /// Builds a chronologically sortable inbox blob path (<c>inbox/pNNN/{ticksUtc}-{kind}-{encodedId}</c>).
    /// </summary>
    public static string InboxBlobName(int partitionId, DateTimeOffset timestampUtc, string kind, string messageId)
        => $"{InboxPrefix}p{partitionId:D3}/{timestampUtc.UtcTicks:D19}-{kind}-{EncodeInstanceId(messageId)}";

    /// <summary>
    /// Builds a deterministic, chronologically sortable, idempotent inbox blob path for outbox messages
    /// using the message's frozen commit timestamp plus its deterministic <paramref name="messageId"/> (V05).
    /// </summary>
    public static string DeterministicInboxBlobName(int partitionId, DateTimeOffset frozenTimestampUtc, string messageId)
        => $"{InboxPrefix}p{partitionId:D3}/{frozenTimestampUtc.UtcTicks:D19}-{EncodeInstanceId(messageId)}";

    public static bool TryParseActiveMarkerPath(
        string blobName,
        int expectedPartitionId,
        out string instanceId,
        out string executionId)
    {
        instanceId = string.Empty;
        executionId = string.Empty;
        string prefix = PartitionActivePrefix(expectedPartitionId);
        if (!blobName.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> remainder = blobName.AsSpan(prefix.Length);
        int slash = remainder.IndexOf('/');
        if (slash <= 0 || slash >= remainder.Length - 1)
        {
            return false;
        }

        instanceId = Uri.UnescapeDataString(remainder[..slash].ToString());
        executionId = Uri.UnescapeDataString(remainder[(slash + 1)..].ToString());
        return instanceId.Length > 0 && executionId.Length > 0;
    }

    public static bool TryParsePartitionBlobName(string blobName, out int partitionId)
    {
        partitionId = -1;
        if (!blobName.StartsWith(PartitionsPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> suffix = blobName.AsSpan(PartitionsPrefix.Length);
        return suffix.Length >= 2
            && suffix[0] == 'p'
            && int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out partitionId);
    }

    public static bool TryParsePartitionedPath(
        string blobName,
        string rootPrefix,
        out int partitionId,
        out string remainder)
    {
        partitionId = -1;
        remainder = string.Empty;
        if (!blobName.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> afterRoot = blobName.AsSpan(rootPrefix.Length);
        int slash = afterRoot.IndexOf('/');
        if (slash < 2 || afterRoot[0] != 'p')
        {
            return false;
        }

        if (!int.TryParse(afterRoot[1..slash], NumberStyles.None, CultureInfo.InvariantCulture, out partitionId))
        {
            return false;
        }

        remainder = afterRoot[(slash + 1)..].ToString();
        return remainder.Length > 0;
    }

    public static void ValidateInstanceId(string instanceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        for (int i = 0; i < instanceId.Length; i++)
        {
            char c = instanceId[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= instanceId.Length || !char.IsLowSurrogate(instanceId[i + 1]))
                {
                    throw new ArgumentException("Instance ID contains an unpaired UTF-16 surrogate character.", nameof(instanceId));
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw new ArgumentException("Instance ID contains an unpaired UTF-16 surrogate character.", nameof(instanceId));
            }
        }

        // U17: Azure Blob Storage enforces a 1,024-character limit on blob names. Account for the longest derived
        // path: active/pNNN/{encodedInstanceId}/{32-char-executionId}.
        const int AzureMaxBlobNameLength = 1024;
        int encodedLength = EncodeInstanceId(instanceId).Length;
        int maxDerivedBlobLength = ActivePrefix.Length + 5 + encodedLength + 1 + 32;
        if (maxDerivedBlobLength > AzureMaxBlobNameLength)
        {
            throw new ArgumentException(
                $"Encoded instance ID length ({encodedLength} characters) exceeds Azure Blob Storage's maximum supported blob path length.",
                nameof(instanceId));
        }
    }

    public static string ValidateFileExtension(string? fileExtension)
    {
        if (string.IsNullOrEmpty(fileExtension))
        {
            return string.Empty;
        }

        const int MaxExtensionLength = 32;
        if (fileExtension.Length > MaxExtensionLength
            || fileExtension[0] != '.'
            || fileExtension.Length < 2
            || fileExtension[^1] == '.'
            || fileExtension.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"History log FileExtension '{fileExtension}' must be empty or 2 to {MaxExtensionLength} characters, start with '.', not end with '.', and not contain '..'.",
                nameof(fileExtension));
        }

        for (int i = 1; i < fileExtension.Length; i++)
        {
            char c = fileExtension[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_'))
            {
                throw new ArgumentException(
                    $"History log FileExtension '{fileExtension}' contains unsupported character '{c}'. Only ASCII letters, digits, '.', '-', and '_' are allowed.",
                    nameof(fileExtension));
            }
        }

        return fileExtension;
    }

    public static string? ValidateContentType(string? contentType)
    {
        if (contentType is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(contentType))
        {
            throw new ArgumentException(
                "History log ContentType must be null or a non-empty MIME media type.",
                nameof(contentType));
        }

        foreach (char c in contentType)
        {
            if (c < 0x20 || c == 0x7F)
            {
                throw new ArgumentException(
                    "History log ContentType must not contain control characters.",
                    nameof(contentType));
            }
        }

        return contentType;
    }

    public static string InstanceBlobName(
        string instanceId,
        string? fileExtension = NdjsonHistoryLogSerializer.DefaultFileExtension)
        => InstancesPrefix + EncodeInstanceId(instanceId) + (fileExtension ?? string.Empty);

    public static string ActiveBlobName(string instanceId) => ActivePrefix + EncodeInstanceId(instanceId);

    public static string InstancePrefixFilter(string instanceIdPrefix)
    {
        if (string.IsNullOrEmpty(instanceIdPrefix))
        {
            return InstancesPrefix;
        }

        // Trailing '.' is escaped as '%2E' for exact IDs ending in '.', while longer IDs keep '.' literal.
        // Trimming a trailing '.' keeps the server-side prefix a true superset; exact StartsWith filtering runs client-side.
        string effectivePrefix = instanceIdPrefix.TrimEnd('.');
        if (effectivePrefix.Length == 0)
        {
            return InstancesPrefix;
        }

        return InstancesPrefix + EncodeCore(effectivePrefix, escapeTrailingDot: false);
    }

    public static string DecodeInstanceIdFromBlobName(string blobName, string prefix, string? fileExtension = null)
    {
        string encoded = blobName.StartsWith(prefix, StringComparison.Ordinal)
            ? blobName[prefix.Length..]
            : blobName;
        if (!string.IsNullOrEmpty(fileExtension) && encoded.EndsWith(fileExtension, StringComparison.Ordinal))
        {
            encoded = encoded[..^fileExtension.Length];
        }

        return Uri.UnescapeDataString(encoded);
    }

    public static string EncodeInstanceId(string instanceId)
    {
        return EncodeCore(instanceId, escapeTrailingDot: true);
    }

    static string EncodeCore(string value, bool escapeTrailingDot)
    {
        StringBuilder sb = new(value.Length);
        Span<byte> utf8Buffer = stackalloc byte[4];

        for (int i = 0; i < value.Length;)
        {
            System.Buffers.OperationStatus status = Rune.DecodeFromUtf16(value.AsSpan(i), out Rune rune, out int charsConsumed);
            bool isLast = (i + charsConsumed) >= value.Length;
            i += charsConsumed;

            if (status == System.Buffers.OperationStatus.Done && rune.IsAscii)
            {
                char c = (char)rune.Value;
                bool isSafe = (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or ':' or '~')
                    || (c == '.' && !(escapeTrailingDot && isLast));

                if (isSafe)
                {
                    sb.Append(c);
                    continue;
                }
            }

            if (status == System.Buffers.OperationStatus.Done)
            {
                int byteCount = rune.EncodeToUtf8(utf8Buffer);
                for (int b = 0; b < byteCount; b++)
                {
                    sb.Append('%');
                    sb.Append(utf8Buffer[b].ToString("X2", CultureInfo.InvariantCulture));
                }
            }
            else
            {
                // Preserve invalid standalone code units deterministically via hex encoding without colliding with U+FFFD.
                char raw = value[i - charsConsumed];
                sb.Append("%U");
                sb.Append(((ushort)raw).ToString("X4", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    public static Dictionary<string, string> CreateBlobMetadata(
        string instanceId,
        string name,
        string? version,
        string executionId,
        OrchestrationRuntimeStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset lastUpdatedAt,
        IReadOnlyDictionary<string, string>? tags,
        long? epoch = null,
        DateTimeOffset? expiresAt = null)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            ["instanceid"] = Uri.EscapeDataString(instanceId),
            ["name"] = Uri.EscapeDataString(name),
            ["executionid"] = Uri.EscapeDataString(executionId ?? string.Empty),
            ["status"] = status.ToString(),
            ["createdat"] = createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["lastupdatedat"] = lastUpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        };

        if (epoch is { } epochVal)
        {
            metadata["epoch"] = epochVal.ToString(CultureInfo.InvariantCulture);
        }

        if (expiresAt is { } expiresAtVal)
        {
            metadata["expiresat"] = expiresAtVal.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrEmpty(version))
        {
            string encodedVersion = Uri.EscapeDataString(version);
            if (EstimateMetadataBytes(metadata) + "version".Length + encodedVersion.Length + 16 <= MaxTotalMetadataBytes)
            {
                metadata["version"] = encodedVersion;
            }
        }

        if (tags is { Count: > 0 })
        {
            string tagsJson = JsonSerializer.Serialize(tags);
            string encodedTags = Convert.ToBase64String(Encoding.UTF8.GetBytes(tagsJson));
            if (encodedTags.Length <= MaxEncodedTagsMetadataLength
                && EstimateMetadataBytes(metadata) + "tags".Length + encodedTags.Length + 16 <= MaxTotalMetadataBytes)
            {
                metadata["tags"] = encodedTags;
            }
            else
            {
                // U17: Flag omitted oversized tags so metadata-only readers fall back to full blob history instead of returning empty tags.
                metadata["tagstrunc"] = "1";
            }
        }

        if (EstimateMetadataBytes(metadata) > MaxTotalMetadataBytes)
        {
            throw new ArgumentException(
                $"Orchestration metadata for instance '{instanceId}' exceeds the Azure Blob Storage 8 KiB metadata limit.");
        }

        return metadata;
    }

    static int EstimateMetadataBytes(IDictionary<string, string> metadata)
    {
        int total = 0;
        foreach (KeyValuePair<string, string> pair in metadata)
        {
            // Account for "x-ms-meta-{key}: {value}\r\n" header overhead.
            total += 14 + pair.Key.Length + pair.Value.Length;
        }

        return total;
    }

    public static bool TryReadMetadataSummary(
        IReadOnlyDictionary<string, string> metadata,
        out InstanceMetadataSummary summary)
    {
        if (!TryGetCaseInsensitive(metadata, "instanceid", out string? rawInstanceId)
            || !TryGetCaseInsensitive(metadata, "name", out string? rawName)
            || !TryGetCaseInsensitive(metadata, "status", out string? rawStatus)
            || !Enum.TryParse(rawStatus, ignoreCase: true, out OrchestrationRuntimeStatus status))
        {
            summary = default!;
            return false;
        }

        string instanceId = Uri.UnescapeDataString(rawInstanceId);
        string name = Uri.UnescapeDataString(rawName);
        string version = TryGetCaseInsensitive(metadata, "version", out string? rawVersion)
            ? Uri.UnescapeDataString(rawVersion)
            : string.Empty;
        string executionId = TryGetCaseInsensitive(metadata, "executionid", out string? rawExecId)
            ? Uri.UnescapeDataString(rawExecId)
            : string.Empty;

        DateTimeOffset createdAt = TryGetCaseInsensitive(metadata, "createdat", out string? rawCreated)
            && DateTimeOffset.TryParse(rawCreated, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedCreated)
                ? parsedCreated
                : default;

        DateTimeOffset lastUpdatedAt = TryGetCaseInsensitive(metadata, "lastupdatedat", out string? rawUpdated)
            && DateTimeOffset.TryParse(rawUpdated, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedUpdated)
                ? parsedUpdated
                : createdAt;

        IReadOnlyDictionary<string, string> tags = ImmutableDictionary<string, string>.Empty;
        if (TryGetCaseInsensitive(metadata, "tags", out string? encodedTags) && !string.IsNullOrEmpty(encodedTags))
        {
            try
            {
                byte[] utf8 = Convert.FromBase64String(encodedTags);
                Dictionary<string, string>? parsedTags = JsonSerializer.Deserialize<Dictionary<string, string>>(utf8);
                if (parsedTags is not null)
                {
                    tags = parsedTags;
                }
            }
            catch (FormatException)
            {
            }
            catch (JsonException)
            {
            }
        }

        long epoch = TryGetCaseInsensitive(metadata, "epoch", out string? rawEpoch)
            && long.TryParse(rawEpoch, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedEpoch)
                ? parsedEpoch
                : 0;

        DateTimeOffset? expiresAt = TryGetCaseInsensitive(metadata, "expiresat", out string? rawExpiresAt)
            && DateTimeOffset.TryParse(rawExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedExpiresAt)
                ? parsedExpiresAt
                : null;

        summary = new InstanceMetadataSummary(
            instanceId,
            name,
            version,
            executionId,
            status,
            createdAt,
            lastUpdatedAt,
            tags,
            epoch,
            expiresAt);
        return true;
    }

    public static Dictionary<string, string> CreateEntityBlobMetadata(
        bool hasState,
        DateTimeOffset lastModifiedUtc,
        int backlogCount,
        bool cleanable,
        long epoch,
        string? commitId,
        string? lockedByInstanceId = null,
        string? lockOwnerExecutionId = null,
        string? lockCriticalSectionId = null)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            ["hasstate"] = hasState ? "1" : "0",
            ["lastmodified"] = lastModifiedUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["backlog"] = Math.Max(0, backlogCount).ToString(CultureInfo.InvariantCulture),
            ["cleanable"] = cleanable ? "1" : "0",
            ["epoch"] = epoch.ToString(CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrEmpty(commitId))
        {
            metadata["commitid"] = commitId;
        }

        if (!string.IsNullOrEmpty(lockedByInstanceId))
        {
            metadata["lockedby"] = Uri.EscapeDataString(lockedByInstanceId);
            if (!string.IsNullOrEmpty(lockOwnerExecutionId))
            {
                metadata["lockexec"] = Uri.EscapeDataString(lockOwnerExecutionId);
            }

            if (!string.IsNullOrEmpty(lockCriticalSectionId))
            {
                metadata["lockcs"] = Uri.EscapeDataString(lockCriticalSectionId);
            }
        }

        if (EstimateMetadataBytes(metadata) > MaxTotalMetadataBytes)
        {
            throw new ArgumentException(
                "Entity blob metadata exceeds the Azure Blob Storage 8 KiB metadata limit.");
        }

        return metadata;
    }

    public static bool TryReadEntityMetadataSummary(
        EntityInstanceId entityId,
        IReadOnlyDictionary<string, string> metadata,
        out EntityMetadataSummary summary)
    {
        if (!TryGetCaseInsensitive(metadata, "hasstate", out string? rawHasState))
        {
            summary = default!;
            return false;
        }

        bool hasState = string.Equals(rawHasState, "1", StringComparison.Ordinal)
            || string.Equals(rawHasState, "true", StringComparison.OrdinalIgnoreCase);

        DateTimeOffset lastModified = TryGetCaseInsensitive(metadata, "lastmodified", out string? rawModified)
            && DateTimeOffset.TryParse(rawModified, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedMod)
                ? parsedMod
                : default;

        int backlog = TryGetCaseInsensitive(metadata, "backlog", out string? rawBacklog)
            && int.TryParse(rawBacklog, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedBacklog)
                ? Math.Max(0, parsedBacklog)
                : 0;

        bool cleanable = TryGetCaseInsensitive(metadata, "cleanable", out string? rawCleanable)
            && (string.Equals(rawCleanable, "1", StringComparison.Ordinal)
                || string.Equals(rawCleanable, "true", StringComparison.OrdinalIgnoreCase));

        long epoch = ReadEpoch(metadata);
        string? commitId = TryGetCaseInsensitive(metadata, "commitid", out string? rawCommit) && !string.IsNullOrEmpty(rawCommit)
            ? rawCommit
            : null;
        string? lockedBy = TryGetCaseInsensitive(metadata, "lockedby", out string? rawLockedBy) && !string.IsNullOrEmpty(rawLockedBy)
            ? Uri.UnescapeDataString(rawLockedBy)
            : null;
        string? lockExec = TryGetCaseInsensitive(metadata, "lockexec", out string? rawLockExec) && !string.IsNullOrEmpty(rawLockExec)
            ? Uri.UnescapeDataString(rawLockExec)
            : null;
        string? lockCs = TryGetCaseInsensitive(metadata, "lockcs", out string? rawLockCs) && !string.IsNullOrEmpty(rawLockCs)
            ? Uri.UnescapeDataString(rawLockCs)
            : null;

        summary = new EntityMetadataSummary(
            entityId,
            hasState,
            lastModified,
            backlog,
            cleanable,
            epoch,
            commitId,
            lockedBy,
            lockExec,
            lockCs);
        return true;
    }

    public static long ReadEpoch(IReadOnlyDictionary<string, string> metadata)
    {
        return TryGetCaseInsensitive(metadata, "epoch", out string? rawEpoch)
            && long.TryParse(rawEpoch, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
                ? parsed
                : 0;
    }

    static bool TryGetCaseInsensitive(IReadOnlyDictionary<string, string> metadata, string key, out string value)
    {
        if (metadata.TryGetValue(key, out string? exact) && exact is not null)
        {
            value = exact;
            return true;
        }

        foreach (KeyValuePair<string, string> pair in metadata)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}

internal sealed record EntityMetadataSummary(
    EntityInstanceId EntityId,
    bool HasState,
    DateTimeOffset LastModifiedTime,
    int BacklogQueueSize,
    bool IsCleanable,
    long Epoch,
    string? CommitId,
    string? LockedBy,
    string? LockOwnerExecutionId,
    string? LockCriticalSectionId);

internal sealed record InstanceMetadataSummary(
    string InstanceId,
    string Name,
    string Version,
    string ExecutionId,
    OrchestrationRuntimeStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastUpdatedAt,
    IReadOnlyDictionary<string, string> Tags,
    long Epoch = 0,
    DateTimeOffset? ExpiresAt = null)
{
    public OrchestrationMetadata ToOrchestrationMetadata(
        bool includeInputsAndOutputs = false,
        DataConverter? dataConverter = null,
        string? serializedInput = null,
        string? serializedOutput = null,
        string? serializedCustomStatus = null,
        TaskFailureDetails? failureDetails = null)
    {
        return new OrchestrationMetadata(this.Name, this.InstanceId)
        {
            RuntimeStatus = this.Status,
            CreatedAt = this.CreatedAt,
            LastUpdatedAt = this.LastUpdatedAt,
            Tags = this.Tags,
            DataConverter = includeInputsAndOutputs ? dataConverter : null,
            SerializedInput = includeInputsAndOutputs ? serializedInput : null,
            SerializedOutput = includeInputsAndOutputs ? serializedOutput : null,
            SerializedCustomStatus = includeInputsAndOutputs ? serializedCustomStatus : null,
            FailureDetails = includeInputsAndOutputs ? failureDetails : null,
        };
    }
}
