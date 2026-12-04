// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.Worker.Grpc;

/// <summary>Coordinates settlement failures for a single GetWorkItems call.</summary>
/// <param name="drainTimeout">Maximum time to wait for other handlers before reconnecting.</param>
sealed class WorkItemStreamRecovery(TimeSpan drainTimeout) : IDisposable
{
    readonly object gate = new();
    readonly CancellationTokenSource stopReading = new();
    int running;
    bool draining;
    bool closed;

    /// <summary>Gets the cancellation token for reads, not for work-item handlers.</summary>
    public CancellationToken ReadCancellation => this.stopReading.Token;

    /// <summary>Registers a handler unless the stream is draining.</summary>
    /// <returns>Whether to dispatch the delivery.</returns>
    public bool TryStartWorkItem()
    {
        lock (this.gate)
        {
            if (this.draining || this.closed)
            {
                // Leave this delivery with the backend for release when the stream closes.
                return false;
            }

            this.running++;
            return true;
        }
    }

    /// <summary>Unregisters a handler and ends the read once a requested drain completes.</summary>
    /// <param name="requestRecovery">Whether the handler could not confirm abandonment.</param>
    public void FinishWorkItem(bool requestRecovery)
    {
        lock (this.gate)
        {
            this.running--;
            if (this.closed)
            {
                // This stream ended independently. Never reset its replacement.
                return;
            }

            if (requestRecovery && !this.draining)
            {
                this.draining = true;
                if (this.running != 0)
                {
                    this.stopReading.CancelAfter(drainTimeout);
                }
            }

            if (this.draining && this.running == 0)
            {
                // Cancel the read, not the handlers, and don't run cancellation callbacks under the lock.
                this.stopReading.CancelAfter(TimeSpan.Zero);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (this.gate)
        {
            this.closed = true;
            this.stopReading.Dispose();
        }
    }
}
