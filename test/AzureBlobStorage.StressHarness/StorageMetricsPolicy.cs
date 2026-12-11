// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Core;
using Azure.Core.Pipeline;

namespace Microsoft.DurableTask.AzureBlobStorage.StressHarness;

/// <summary>
/// Azure SDK HTTP pipeline policy that counts storage requests, delete calls, list calls,
/// ETag conflicts (HTTP 412), and throttling/transient errors (HTTP 429/503/5xx).
/// </summary>
internal sealed class StorageMetricsPolicy : HttpPipelineSynchronousPolicy
{
    long totalRequests;
    long deleteRequests;
    long listRequests;
    long http412Count;
    long http429Count;
    long http503Count;
    long otherServerErrors;

    /// <inheritdoc/>
    public override void OnSendingRequest(HttpMessage message)
    {
        Interlocked.Increment(ref this.totalRequests);

        if (message.Request.Method == RequestMethod.Delete)
        {
            Interlocked.Increment(ref this.deleteRequests);
        }
        else if (message.Request.Method == RequestMethod.Get
            && message.Request.Uri.Query.Contains("comp=list", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref this.listRequests);
        }
    }

    /// <inheritdoc/>
    public override void OnReceivedResponse(HttpMessage message)
    {
        if (!message.HasResponse)
        {
            return;
        }

        int status = message.Response.Status;
        switch (status)
        {
            case 412:
                Interlocked.Increment(ref this.http412Count);
                break;
            case 429:
                Interlocked.Increment(ref this.http429Count);
                break;
            case 503:
                Interlocked.Increment(ref this.http503Count);
                break;
            case >= 500:
                Interlocked.Increment(ref this.otherServerErrors);
                break;
        }
    }

    /// <summary>
    /// Returns a point-in-time snapshot of cumulative Azure Storage HTTP counters.
    /// </summary>
    public StorageHttpSnapshot GetSnapshot()
    {
        return new StorageHttpSnapshot(
            TotalRequests: Volatile.Read(ref this.totalRequests),
            DeleteRequests: Volatile.Read(ref this.deleteRequests),
            ListRequests: Volatile.Read(ref this.listRequests),
            Http412Count: Volatile.Read(ref this.http412Count),
            Http429Count: Volatile.Read(ref this.http429Count),
            Http503Count: Volatile.Read(ref this.http503Count),
            OtherServerErrors: Volatile.Read(ref this.otherServerErrors));
    }
}

/// <summary>
/// Point-in-time Azure Storage HTTP traffic counters.
/// </summary>
internal readonly record struct StorageHttpSnapshot(
    long TotalRequests,
    long DeleteRequests,
    long ListRequests,
    long Http412Count,
    long Http429Count,
    long Http503Count,
    long OtherServerErrors);
