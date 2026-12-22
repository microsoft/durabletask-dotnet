// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Worker.Grpc;

/// <summary>
/// Reason a <see cref="WorkItemStreamConsumer.ConsumeAsync"/> invocation terminated.
/// </summary>
internal enum WorkItemStreamOutcome
{
    /// <summary>The outer cancellation token was signalled (worker shutdown).</summary>
    Shutdown,

    /// <summary>The silent-disconnect timer fired (no item or health ping arrived in time).</summary>
    SilentDisconnect,

    /// <summary>The stream completed without exception (e.g. server-initiated graceful close).</summary>
    GracefulDrain,

    /// <summary>The worker stopped reading because it could not confirm that a work item was abandoned.</summary>
    SettlementFailure,
}

/// <summary>Result of consuming a work-item stream.</summary>
/// <param name="Outcome">Why the loop terminated.</param>
/// <param name="FirstMessageObserved">Whether the stream delivered work or a regular ping.</param>
internal readonly record struct WorkItemStreamResult(WorkItemStreamOutcome Outcome, bool FirstMessageObserved);

/// <summary>
/// Consumes a work-item stream and classifies its termination. Owns the silent-disconnect timeout
/// wiring and the catch chain that distinguishes a wedged stream (silent disconnect) from a normal
/// graceful drain or a worker shutdown. Per-item dispatch is delegated to the caller via the
/// <c>onItem</c> callback.
/// </summary>
/// <remarks>
/// The <c>onItem</c> callback is synchronous because production dispatch is fire-and-forget.
/// </remarks>
internal static class WorkItemStreamConsumer
{
    // Stay just below the historical CancelAfter(TimeSpan) ceiling so extremely large configuration
    // values are still treated as "effectively infinite" without depending on framework-specific edge cases.
    static readonly TimeSpan MaxSupportedCancelAfterTimeout = TimeSpan.FromMilliseconds(int.MaxValue - 1d);

    /// <summary>
    /// Consume a work-item stream until shutdown, disconnect, graceful drain, or settlement recovery.
    /// </summary>
    /// <param name="openStream">
    /// Factory that opens the stream with linked cancellation and a receipt callback. The callback
    /// records real deliveries handled without yielding them; yielded items are observed automatically.
    /// </param>
    /// <param name="silentDisconnectTimeout">
    /// How long to wait between successive items (or health pings) before treating the stream as
    /// silently disconnected. Non-positive values disable detection entirely.
    /// </param>
    /// <param name="onItem">
    /// Synchronous per-item dispatch. Invoked once per delivered work item, after the silent-disconnect
    /// timer has been re-armed.
    /// </param>
    /// <param name="onFirstMessage">
    /// Called once when the stream delivers its first work item or regular ping.
    /// </param>
    /// <param name="cancellation">Outer worker cancellation token.</param>
    /// <param name="onSilentDisconnectTimerArmed">
    /// Test-only observability hook invoked synchronously every time the silent-disconnect timer is
    /// (re-)armed -- once before the read loop starts, and once per item, immediately before that
    /// item is dispatched. Always <see langword="null"/> in production; lets tests prove the
    /// per-item reset actually happens (and in what order relative to dispatch) without depending on
    /// real elapsed time. Never invoked when <paramref name="silentDisconnectTimeout"/> disables
    /// detection.
    /// </param>
    /// <param name="recovery">Coordinates the incoming ping timeout with settlement recovery.</param>
    /// <param name="sendHeartbeats">Sends heartbeats for this stream until its token is canceled.</param>
    /// <returns>The outcome and whether the stream delivered work or a regular ping.</returns>
    public static async Task<WorkItemStreamResult> ConsumeAsync(
        Func<CancellationToken, Action, IAsyncEnumerable<P.WorkItem>> openStream,
        TimeSpan silentDisconnectTimeout,
        Action<P.WorkItem> onItem,
        Action? onFirstMessage,
        CancellationToken cancellation,
        Action? onSilentDisconnectTimerArmed = null,
        WorkItemStreamRecovery? recovery = null,
        Func<P.HealthPing, CancellationToken, Task>? sendHeartbeats = null)
    {
        bool silentDisconnectEnabled = silentDisconnectTimeout > TimeSpan.Zero;

        // Clamp enormous values once up-front so the timer-reset path can simply re-arm the same window.
        TimeSpan effectiveTimeout = ClampCancelAfterTimeout(silentDisconnectTimeout);

        using CancellationTokenSource timeoutSource = new();
        void ArmSilentDisconnectTimer()
        {
            if (silentDisconnectEnabled)
            {
                timeoutSource.CancelAfter(effectiveTimeout);
                onSilentDisconnectTimerArmed?.Invoke();
            }
        }

        // Ignore heartbeat timeouts during a drain. Cancelling the read would close the stream early.
        using CancellationTokenRegistration heartbeatRegistration = recovery != null && silentDisconnectEnabled
            ? timeoutSource.Token.Register(recovery.OnSilentDisconnect)
            : default;
        CancellationToken readCancellation = recovery?.ReadCancellation ?? timeoutSource.Token;
        using CancellationTokenSource tokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellation, readCancellation);

        // Arm once before reading so the initial gap before the first message is also bounded.
        ArmSilentDisconnectTimer();

        bool firstMessageObserved = false;

        void ObserveMessage()
        {
            ArmSilentDisconnectTimer();

            if (!firstMessageObserved)
            {
                firstMessageObserved = true;
                onFirstMessage?.Invoke();
            }
        }

        Task? heartbeats = null;
        try
        {
            await foreach (P.WorkItem workItem in openStream(tokenSource.Token, ObserveMessage).ConfigureAwait(false))
            {
                if (!firstMessageObserved && heartbeats is null && sendHeartbeats is not null &&
                    workItem.HealthPing is { HeartbeatToken.Length: > 0 } ping &&
                    ping.HeartbeatInterval is { Seconds: > 0 } or { Seconds: 0, Nanos: > 0 })
                {
                    // The stream can fail right after the opening ping. Keep the retry counters until the next message.
                    ArmSilentDisconnectTimer();
                    heartbeats = sendHeartbeats(ping, tokenSource.Token);
                }
                else
                {
                    ObserveMessage();
                }

                onItem(workItem);
            }
        }
        catch (OperationCanceledException) when (tokenSource.IsCancellationRequested)
        {
            // Classify the local cancellation below.
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled
            && tokenSource.IsCancellationRequested
            && !cancellation.IsCancellationRequested)
        {
            // grpc-dotnet surfaces local read cancellation as Cancelled by default.
        }
        finally
        {
            if (heartbeats is not null)
            {
                // Stop the read timer so cleanup can't turn a graceful close into a timeout.
                timeoutSource.CancelAfter(Timeout.Infinite);

                // Stop heartbeats when the server closes the stream but the worker keeps running.
                tokenSource.Cancel();
                try
                {
                    await heartbeats.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (tokenSource.IsCancellationRequested)
                {
                    // The stream ended while waiting for the next heartbeat.
                }
            }
        }

        if (cancellation.IsCancellationRequested)
        {
            return new WorkItemStreamResult(WorkItemStreamOutcome.Shutdown, firstMessageObserved);
        }

        if (readCancellation.IsCancellationRequested)
        {
            return new WorkItemStreamResult(
                recovery?.IsDraining == true ? WorkItemStreamOutcome.SettlementFailure : WorkItemStreamOutcome.SilentDisconnect,
                firstMessageObserved);
        }

        return new WorkItemStreamResult(WorkItemStreamOutcome.GracefulDrain, firstMessageObserved);
    }

    static TimeSpan ClampCancelAfterTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return timeout;
        }

        return timeout <= MaxSupportedCancelAfterTimeout
            ? timeout
            : MaxSupportedCancelAfterTimeout;
    }
}
