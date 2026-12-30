// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.ExportHistory;

/// <summary>
/// Options for Azure Storage configuration for export history jobs.
/// Supports connection string-based authentication.
/// </summary>
public sealed class ExportHistoryStorageOptions
{
    /// <summary>
    /// Gets or sets the Azure Storage connection string to the customer's storage account.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the blob container name where export data will be stored.
    /// </summary>
    public string ContainerName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional prefix for blob paths.
    /// </summary>
    public string? Prefix { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to reject standalone <c>.</c> and <c>..</c> path segments
    /// in the resolved container and prefix, including percent-encoded forms. Defaults to <see langword="false"/>.
    /// </summary>
    public bool RejectRelativePathSegments { get; set; }

    /// <summary>
    /// Checks the resolved export destination against this host's settings.
    /// </summary>
    /// <param name="container">The selected container name.</param>
    /// <param name="prefix">The resolved blob prefix, if any.</param>
    internal void ValidateDestination(string container, string? prefix)
    {
        if (this.RejectRelativePathSegments)
        {
            ValidatePathSegments(container, nameof(container));
            ValidatePathSegments(prefix, nameof(prefix));
        }
    }

    static void ValidatePathSegments(string? path, string parameterName)
    {
        // Decode only for comparison. The original name is passed to Blob Storage.
        if (path is not null && Uri.UnescapeDataString(path).Split('/', '\\').Any(segment => segment is "." or ".."))
        {
            throw new ArgumentException("Export destinations cannot contain '.' or '..' path segments.", parameterName);
        }
    }
}
