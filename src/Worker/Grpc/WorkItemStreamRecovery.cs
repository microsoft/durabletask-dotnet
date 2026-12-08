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
    volatile bool draining;
    bool silentDisconnect;
    bool dispatchStopped;
    bool closed;

    /// <summary>Gets the cancellation token for reads, not for work-item handlers.</summary>
    public CancellationToken ReadCancellation => this.stopReading.Token;

    /// <summary>Gets a value indicating whether the reader should stop requesting new deliveries.</summary>
    public bool IsDraining => this.draining;

    /// <summary>Cancels a silent stream unless a settlement drain already owns the pending read.</summary>
    public void OnSilentDisconnect()
    {
        lock (this.gate)
        {
            if (!this.closed && !this.draining)
            {
                this.silentDisconnect = true;
                this.stopReading.CancelAfter(TimeSpan.Zero);
            }
        }
    }

    /// <summary>Counts a delivery, including one returned by a read already in flight when draining began.</summary>
    public void StartWorkItem()
    {
        lock (this.gate)
        {
            this.running++;
        }
    }

    /// <summary>Signals that the reader has handed off its last delivery and will not issue another read.</summary>
    public void StopDispatching()
    {
        lock (this.gate)
        {
            this.dispatchStopped = true;
            this.CancelIfDrained();
        }
    }

    /// <summary>Unregisters a handler and ends the read once a requested drain completes.</summary>
    /// <param name="requestRecovery">Whether the handler could not confirm abandonment.</param>
    public void FinishWorkItem(bool requestRecovery)
    {
        lock (this.gate)
        {
            this.running--;
            if (this.closed || this.silentDisconnect)
            {
                // This stream ended independently. Never reset its replacement.
                return;
            }

            if (requestRecovery && !this.draining)
            {
                this.draining = true;
                this.stopReading.CancelAfter(drainTimeout);
            }

            this.CancelIfDrained();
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

    void CancelIfDrained()
    {
        // A zero handler count is only final once the reader can no longer register a returned delivery.
        if (this.dispatchStopped && this.running == 0)
        {
            this.stopReading.CancelAfter(TimeSpan.Zero);
        }
    }
}
