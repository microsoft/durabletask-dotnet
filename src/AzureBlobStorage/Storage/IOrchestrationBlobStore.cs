// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.DurableTask.Client;

namespace Microsoft.DurableTask.AzureBlobStorage.Storage;

/// <summary>
/// Internal abstraction over Azure Blob Storage operations for orchestration append blobs, active markers,
/// blob metadata queries, and per-instance leases.
/// </summary>
internal interface IOrchestrationBlobStore
{
    /// <summary>
    /// Ensures the backing blob container exists.
    /// </summary>
    Task EnsureContainerExistsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Creates or resets an append blob at 0 bytes with initial metadata.
    /// </summary>
    /// <param name="blobName">The blob path within the container.</param>
    /// <param name="metadata">Initial ASCII-safe metadata key/value pairs.</param>
    /// <param name="leaseId">Optional active lease ID when resetting an existing leased append blob.</param>
    /// <param name="ifNoneMatch">If <c>true</c>, fails with <see cref="BlobAlreadyExistsException"/> when the blob already exists.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task CreateAppendBlobAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        bool ifNoneMatch,
        CancellationToken cancellationToken);

    /// <summary>
    /// Appends bytes to an append blob under an active lease and exact append-position guard,
    /// automatically chunking payloads larger than <paramref name="maxBlockSizeBytes"/>.
    /// </summary>
    /// <param name="blobName">The blob path within the container.</param>
    /// <param name="content">The bytes to append.</param>
    /// <param name="leaseId">The active lease ID fencing this write.</param>
    /// <param name="expectedAppendOffset">The expected current byte length of the append blob.</param>
    /// <param name="maxBlockSizeBytes">Maximum bytes per single <c>AppendBlock</c> call.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The new byte offset after all chunks have been appended.</returns>
    Task<long> AppendBytesAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        string leaseId,
        long expectedAppendOffset,
        int maxBlockSizeBytes,
        CancellationToken cancellationToken);

    /// <summary>
    /// Replaces blob metadata on an existing blob, fenced by an optional active lease ID.
    /// </summary>
    Task SetMetadataAsync(
        string blobName,
        IDictionary<string, string> metadata,
        string? leaseId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Downloads a blob's bytes and metadata, or returns <c>null</c> if the blob does not exist.
    /// </summary>
    Task<BlobDownloadData?> DownloadAsync(string blobName, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a blob's metadata and byte length without downloading its body, or returns <c>null</c> if it does not exist.
    /// </summary>
    Task<BlobPropertiesData?> GetPropertiesAsync(string blobName, CancellationToken cancellationToken);

    /// <summary>
    /// Uploads (creates or overwrites) a block blob.
    /// </summary>
    Task UploadBlockBlobAsync(
        string blobName,
        ReadOnlyMemory<byte> content,
        IDictionary<string, string>? metadata,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a blob if it exists.
    /// </summary>
    Task<bool> DeleteBlobIfExistsAsync(
        string blobName,
        string? leaseId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists blobs matching <paramref name="prefix"/>.
    /// </summary>
    IAsyncEnumerable<BlobListItemData> ListBlobsAsync(
        string prefix,
        bool includeMetadata,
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

internal sealed record BlobDownloadData(
    ReadOnlyMemory<byte> Content,
    IReadOnlyDictionary<string, string> Metadata,
    long ContentLength);

internal sealed record BlobPropertiesData(
    IReadOnlyDictionary<string, string> Metadata,
    long ContentLength);

internal sealed record BlobListItemData(
    string Name,
    IReadOnlyDictionary<string, string> Metadata);

internal sealed class BlobAlreadyExistsException(string message, Exception? inner = null)
    : Exception(message, inner);

internal sealed class BlobLeaseFencedException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// Helpers for blob paths and ASCII-safe Azure Blob metadata encoding for orchestration instances.
/// </summary>
internal static class BlobNaming
{
    public const string InstancesPrefix = "instances/";
    public const string ActivePrefix = "active/";

    const int MaxEncodedTagsMetadataLength = 2048;

    public static string InstanceBlobName(string instanceId) => InstancesPrefix + EncodeInstanceId(instanceId);

    public static string ActiveBlobName(string instanceId) => ActivePrefix + EncodeInstanceId(instanceId);

    public static string InstancePrefixFilter(string instanceIdPrefix)
    {
        if (string.IsNullOrEmpty(instanceIdPrefix))
        {
            return InstancesPrefix;
        }

        // Encode everything except the trailing-dot guard so prefix listing remains a superset of matching blobs.
        return InstancesPrefix + EncodeCore(instanceIdPrefix, escapeTrailingDot: false);
    }

    public static string DecodeInstanceIdFromBlobName(string blobName, string prefix)
    {
        string encoded = blobName.StartsWith(prefix, StringComparison.Ordinal)
            ? blobName[prefix.Length..]
            : blobName;
        return Uri.UnescapeDataString(encoded);
    }

    public static string EncodeInstanceId(string instanceId)
    {
        return EncodeCore(instanceId, escapeTrailingDot: true);
    }

    static string EncodeCore(string value, bool escapeTrailingDot)
    {
        StringBuilder sb = new(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool isLast = i == value.Length - 1;
            bool isSafe = (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or ':' or '~')
                || (c == '.' && !(escapeTrailingDot && isLast));

            if (isSafe)
            {
                sb.Append(c);
            }
            else
            {
                byte[] bytes = Encoding.UTF8.GetBytes([c]);
                foreach (byte b in bytes)
                {
                    sb.Append('%');
                    sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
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
        IReadOnlyDictionary<string, string>? tags)
    {
        Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
        {
            ["instanceid"] = Uri.EscapeDataString(instanceId),
            ["name"] = Uri.EscapeDataString(name),
            ["executionid"] = executionId,
            ["status"] = status.ToString(),
            ["createdat"] = createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["lastupdatedat"] = lastUpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        };

        if (!string.IsNullOrEmpty(version))
        {
            metadata["version"] = Uri.EscapeDataString(version);
        }

        if (tags is { Count: > 0 })
        {
            string tagsJson = JsonSerializer.Serialize(tags);
            string encodedTags = Convert.ToBase64String(Encoding.UTF8.GetBytes(tagsJson));
            if (encodedTags.Length <= MaxEncodedTagsMetadataLength)
            {
                metadata["tags"] = encodedTags;
            }
        }

        return metadata;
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
            ? rawExecId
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

        summary = new InstanceMetadataSummary(
            instanceId,
            name,
            version,
            executionId,
            status,
            createdAt,
            lastUpdatedAt,
            tags);
        return true;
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

internal sealed record InstanceMetadataSummary(
    string InstanceId,
    string Name,
    string Version,
    string ExecutionId,
    OrchestrationRuntimeStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastUpdatedAt,
    IReadOnlyDictionary<string, string> Tags)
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
