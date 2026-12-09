// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Converters;

namespace Microsoft.DurableTask.Client;

/// <summary>
/// Common options for <see cref="DurableTaskClient" />.
/// </summary>
public class DurableTaskClientOptions
{
    DataConverter dataConverter = JsonDataConverter.Default;

    /// <summary>
    /// Gets or sets the version of orchestrations that will be created.
    /// </summary>
    /// <remarks>
    /// Currently, this is sourced from the AzureManaged client options.
    /// </remarks>
    public string DefaultVersion { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the data converter. Default value is <see cref="JsonDataConverter.Default" />.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is used for serializing inputs and outputs of <see cref="ITaskOrchestrator" />.
    /// </para><para>
    /// When set to <c>null</c>, this will revert to <see cref="JsonDataConverter.Default" />.
    /// </para><para>
    /// Alternatively, you may add a DataConverter as a singleton service to the service container and this will be
    /// populated from that service (only if not manually set).
    /// </para><para>
    /// WARNING: When changing this value, ensure backwards compatibility is preserved for any in-flight
    /// orchestrations. If it is not, deserialization may fail.
    /// </para>
    /// </remarks>
    public DataConverter DataConverter
    {
        get => this.dataConverter;
        set
        {
            if (value is null)
            {
                this.dataConverter = JsonDataConverter.Default;
                this.DataConverterExplicitlySet = false;
            }
            else
            {
                this.dataConverter = value;
                this.DataConverterExplicitlySet = true;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether <see cref="DataConverter" /> was explicitly set or not.
    /// </summary>
    internal bool DataConverterExplicitlySet { get; private set; }

    /// <summary>
    /// Applies these option values to another.
    /// </summary>
    /// <param name="other">The other options object to apply to.</param>
    internal void ApplyTo(DurableTaskClientOptions other)
    {
        if (other is not null)
        {
            if (!other.DataConverterExplicitlySet)
            {
                other.DataConverter = this.DataConverter;
            }

            if (!string.IsNullOrWhiteSpace(this.DefaultVersion))
            {
                other.DefaultVersion = this.DefaultVersion;
            }
        }
    }
}
