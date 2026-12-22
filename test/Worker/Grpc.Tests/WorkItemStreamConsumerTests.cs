// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Grpc.Core;
using Microsoft.DurableTask.Worker.Grpc;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Worker.Grpc.Tests;

public class WorkItemStreamConsumerTests
{
    static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(150);

    [Fact]
    public async Task EmptyStream_ReturnsGracefulDrain()
    {
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (_, _) => EmptyStream(),
            silentDisconnectTimeout: TimeSpan.FromSeconds(5),
            onItem: _ => throw new InvalidOperationException("onItem should not be invoked"),
            onFirstMessage: () => throw new InvalidOperationException("onFirstMessage should not be invoked"),
            cancellation: CancellationToken.None);

        result.Outcome.Should().Be(WorkItemStreamOutcome.GracefulDrain);
        result.FirstMessageObserved.Should().BeFalse();
    }

    [Fact]
    public async Task StreamWithItems_ReturnsGracefulDrain_AndFiresCallbacks()
    {
        P.WorkItem item1 = new() { HealthPing = new P.HealthPing() };
        P.WorkItem item2 = new() { HealthPing = new P.HealthPing() };
        List<P.WorkItem> received = new();
        int firstMessageCount = 0;

        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (_, _) => StreamOf(item1, item2),
            silentDisconnectTimeout: TimeSpan.FromSeconds(5),
            onItem: received.Add,
            onFirstMessage: () => firstMessageCount++,
            cancellation: CancellationToken.None);

        result.Outcome.Should().Be(WorkItemStreamOutcome.GracefulDrain);
        result.FirstMessageObserved.Should().BeTrue();
        received.Should().BeEquivalentTo(new[] { item1, item2 }, o => o.WithStrictOrdering());
        firstMessageCount.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonYieldedReceipts_MarkStreamObservedWithoutDispatchAsync(bool yieldHealthyItem)
    {
        // Arrange
        List<P.WorkItem> received = [];
        int firstMessages = 0;

        // Act
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (_, observe) => StreamWithReceipts(observe, yieldHealthyItem),
            silentDisconnectTimeout: TimeSpan.Zero,
            onItem: received.Add,
            onFirstMessage: () => firstMessages++,
            cancellation: CancellationToken.None);

        // Assert
        Assert.Equal(WorkItemStreamOutcome.GracefulDrain, result.Outcome);
        Assert.True(result.FirstMessageObserved);
        Assert.Equal(1, firstMessages);
        Assert.Equal(yieldHealthyItem ? 1 : 0, received.Count);
    }

    [Fact]
    public async Task VeryLargeSilentDisconnectTimeout_IsClamped_AndStreamCanStillComplete()
    {
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (_, _) => EmptyStream(),
            silentDisconnectTimeout: TimeSpan.FromDays(365),
            onItem: _ => throw new InvalidOperationException("onItem should not be invoked"),
            onFirstMessage: null,
            cancellation: CancellationToken.None);

        result.Outcome.Should().Be(WorkItemStreamOutcome.GracefulDrain);
        result.FirstMessageObserved.Should().BeFalse();
    }

    [Fact]
    public async Task HangingStream_SurfacingOce_ReturnsSilentDisconnect()
    {
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (ct, _) => HangingStream(ct, throwAsRpc: false),
            silentDisconnectTimeout: ShortTimeout,
            onItem: _ => { },
            onFirstMessage: null,
            cancellation: CancellationToken.None);

        result.Outcome.Should().Be(WorkItemStreamOutcome.SilentDisconnect);
        result.FirstMessageObserved.Should().BeFalse();
    }

    /// <summary>
    /// Regression test for the C1 silent-disconnect bug. grpc-dotnet by default surfaces a linked-token
    /// cancellation as <see cref="RpcException"/>(StatusCode.Cancelled), not <see cref="OperationCanceledException"/>.
    /// Pre-fix this exception propagated past the silent-disconnect branch and the channel-recreate
    /// callback was never invoked.
    /// </summary>
    [Fact]
    public async Task HangingStream_SurfacingRpcCancelled_ReturnsSilentDisconnect()
    {
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (ct, _) => HangingStream(ct, throwAsRpc: true),
            silentDisconnectTimeout: ShortTimeout,
            onItem: _ => { },
            onFirstMessage: null,
            cancellation: CancellationToken.None);

        result.Outcome.Should().Be(WorkItemStreamOutcome.SilentDisconnect);
        result.FirstMessageObserved.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerHeartbeats_OnlyStartFromTheOpeningPingAsync(bool firstDeliveryFailed)
    {
        // 1. Start with an empty ping or a delivery handled before dispatch.
        int started = 0;
        P.WorkItem late = OpeningPing();

        // 2. A later ping must not start heartbeats.
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            (_, observe) =>
            {
                if (firstDeliveryFailed)
                {
                    observe();
                    return StreamOf(late);
                }

                return StreamOf(new P.WorkItem { HealthPing = new() }, late);
            },
            ShortTimeout,
            _ => { },
            null,
            CancellationToken.None,
            sendHeartbeats: (_, _) =>
            {
                started++;
                return Task.CompletedTask;
            });
        Assert.Equal(WorkItemStreamOutcome.GracefulDrain, result.Outcome);
        Assert.Equal(0, started);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-1000)]
    public async Task WorkerHeartbeats_NonPositiveIntervalCountsAsRegularPingAsync(int intervalMilliseconds)
    {
        // 1. Send a token with a zero or negative interval.
        P.WorkItem ping = OpeningPing(TimeSpan.FromMilliseconds(intervalMilliseconds));
        List<P.WorkItem> received = [];
        int firstMessages = 0;
        int started = 0;

        // 2. Close the stream right after the ping.
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            (_, _) => StreamOf(ping),
            ShortTimeout,
            received.Add,
            () => firstMessages++,
            CancellationToken.None,
            sendHeartbeats: (_, _) =>
            {
                started++;
                return Task.CompletedTask;
            });

        // 3. Count the ping as a message and skip heartbeats.
        Assert.Equal(WorkItemStreamOutcome.GracefulDrain, result.Outcome);
        Assert.True(result.FirstMessageObserved);
        Assert.Equal(1, firstMessages);
        Assert.Same(ping, Assert.Single(received));
        Assert.Equal(0, started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerHeartbeats_StopOnCloseOrSilentDisconnectAsync(bool silent)
    {
        // 1. Start the heartbeat loop and then close the stream or stop sending.
        int timerArms = 0;
        CancellationToken heartbeatToken = default;
        async IAsyncEnumerable<P.WorkItem> Stream([EnumeratorCancellation] CancellationToken ct)
        {
            yield return OpeningPing();
            if (silent)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
        }

        // 2. End the stream while the heartbeat is still waiting.
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            (ct, _) => Stream(ct),
            ShortTimeout,
            _ => { },
            null,
            CancellationToken.None,
            onSilentDisconnectTimerArmed: () => timerArms++,
            sendHeartbeats: (_, ct) =>
            {
                heartbeatToken = ct;
                return Task.Delay(Timeout.Infinite, ct);
            }).WaitAsync(TimeSpan.FromSeconds(5));

        // 3. The opening ping restarts the timer but leaves the retry counters alone.
        Assert.Equal(2, timerArms);
        Assert.False(result.FirstMessageObserved);

        // 4. Cleanup cancels the heartbeat and preserves the reason for closing.
        Assert.True(heartbeatToken.IsCancellationRequested);
        Assert.Equal(silent ? WorkItemStreamOutcome.SilentDisconnect : WorkItemStreamOutcome.GracefulDrain, result.Outcome);
    }

    [Fact]
    public async Task HeartbeatDuringSettlementDrain_DoesNotCancelPendingReadAsync()
    {
        // 1. Start a drain while a handler is running and a read is pending.
        CancellationToken heartbeatToken = default;
        using WorkItemStreamRecovery recovery = new(Timeout.InfiniteTimeSpan);
        recovery.StartWorkItem();
        recovery.StartWorkItem();
        TaskCompletionSource deliver = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<P.WorkItem> PendingRead([EnumeratorCancellation] CancellationToken ct)
        {
            yield return OpeningPing();
            await deliver.Task.WaitAsync(ct);
            yield return new P.WorkItem { HealthPing = new P.HealthPing() };
            recovery.StopDispatching();
            await Task.Delay(Timeout.Infinite, ct);
        }

        Task<WorkItemStreamResult> consume = WorkItemStreamConsumer.ConsumeAsync(
            (ct, _) => PendingRead(ct),
            ShortTimeout,
            _ => { },
            null,
            CancellationToken.None,
            recovery: recovery,
            sendHeartbeats: (_, ct) =>
            {
                heartbeatToken = ct;
                return Task.Delay(Timeout.Infinite, ct);
            });
        recovery.RequestRecovery();
        recovery.FinishWorkItem();

        // 2. Keep the read and outgoing heartbeats alive during the drain.
        await Assert.ThrowsAsync<TimeoutException>(() => consume.WaitAsync(ShortTimeout + ShortTimeout));
        Assert.True(heartbeatToken.CanBeCanceled);
        Assert.False(heartbeatToken.IsCancellationRequested);
        deliver.SetResult();
        recovery.FinishWorkItem();

        // 3. End the heartbeat loop when the last handler finishes.
        WorkItemStreamResult result = await consume.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(heartbeatToken.IsCancellationRequested);
        Assert.Equal(WorkItemStreamOutcome.SettlementFailure, result.Outcome);
        Assert.True(result.FirstMessageObserved);
    }

    [Fact]
    public async Task HeartbeatBeforeSettlementFailure_RemainsSilentDisconnectAsync()
    {
        // Arrange
        using WorkItemStreamRecovery recovery = new(Timeout.InfiniteTimeSpan);
        recovery.StartWorkItem();

        // Act
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            (ct, _) => HangingStream(ct, throwAsRpc: true), ShortTimeout, _ => { }, null, CancellationToken.None, recovery: recovery);
        recovery.RequestRecovery();
        recovery.FinishWorkItem();

        // Assert
        Assert.Equal(WorkItemStreamOutcome.SilentDisconnect, result.Outcome);
        Assert.False(recovery.IsDraining);
    }

    [Fact]
    public async Task OuterCancellation_WithOceFromStream_ReturnsShutdown()
    {
        // When the inner stream surfaces cancellation as OperationCanceledException, the helper
        // classifies the termination and returns Shutdown.
        using CancellationTokenSource outer = new();
        outer.CancelAfter(ShortTimeout);

        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (ct, _) => HangingStream(ct, throwAsRpc: false),
            silentDisconnectTimeout: TimeSpan.FromSeconds(30),
            onItem: _ => { },
            onFirstMessage: null,
            cancellation: outer.Token);

        result.Outcome.Should().Be(WorkItemStreamOutcome.Shutdown);
        result.FirstMessageObserved.Should().BeFalse();
    }

    [Fact]
    public async Task OuterCancellation_WithRpcCancelledFromStream_PropagatesException()
    {
        // When the inner stream surfaces outer cancellation as RpcException(Cancelled), the helper
        // does NOT classify it as Shutdown — the caller's outer catch chain (ExecuteAsync) handles
        // RpcException(Cancelled)-during-shutdown. Adding it to the helper would conflict with the
        // post-fix silent-disconnect catch, which scopes RpcException(Cancelled) handling to the case
        // where the timeout source — not the outer cancellation — fired.
        using CancellationTokenSource outer = new();
        outer.CancelAfter(ShortTimeout);

        Func<Task> act = () => WorkItemStreamConsumer.ConsumeAsync(
            openStream: (ct, _) => HangingStream(ct, throwAsRpc: true),
            silentDisconnectTimeout: TimeSpan.FromSeconds(30),
            onItem: _ => { },
            onFirstMessage: null,
            cancellation: outer.Token);

        await act.Should().ThrowAsync<RpcException>().Where(e => e.StatusCode == StatusCode.Cancelled);
    }

    [Fact]
    public async Task PerItem_HeartbeatReset_KeepsTimerAlive()
    {
        // Proves the per-item timer reset -- not just a single arm at loop start -- is what keeps the
        // stream alive. Earlier versions of this test tried to prove the reset by racing real per-item
        // delays (each comfortably under the timeout) against the real silent-disconnect timeout (so
        // their sum comfortably exceeded it). That was still flaky under CI scheduling pressure: any
        // continuation between the "item processed" signal and the next write could be delayed by the
        // thread pool/scheduler, silently inflating an intended-short gap past the timeout even though
        // production was correct.
        //
        // This version removes wall-clock timing from the assertion entirely. ConsumeAsync exposes a
        // test-only observability hook that fires every time the silent-disconnect timer is (re-)armed:
        // once before the read loop starts, and once per item, immediately before that item is
        // dispatched to onItem. By recording the exact interleaving of "armed" and "item" events, the
        // test proves the structural guarantee directly -- an arm precedes every item, and the total arm
        // count is itemCount + 1 -- instead of inferring it from elapsed real time. A regression that
        // only arms the timer once at loop start (and never re-arms it per item) fails this assertion
        // deterministically, with no dependency on scheduler timing.
        const int itemCount = 5;
        List<string> events = new();
        int itemIndex = 0;

        P.WorkItem[] items = new P.WorkItem[itemCount];
        for (int i = 0; i < itemCount; i++)
        {
            items[i] = new P.WorkItem { HealthPing = new P.HealthPing() };
        }

        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (_, _) => StreamOf(items),
            silentDisconnectTimeout: TimeSpan.FromMilliseconds(500),
            onItem: _ => events.Add($"item{itemIndex++}"),
            onFirstMessage: null,
            cancellation: CancellationToken.None,
            onSilentDisconnectTimerArmed: () => events.Add("armed"));

        result.Outcome.Should().Be(WorkItemStreamOutcome.GracefulDrain);
        result.FirstMessageObserved.Should().BeTrue();

        // 1 initial arm (before the loop starts) + 1 re-arm per item.
        events.Count(e => e == "armed").Should().Be(itemCount + 1);

        // Every item must be immediately preceded by its own re-arm, and the very first event overall
        // is the initial pre-loop arm.
        events[0].Should().Be("armed");
        for (int i = 0; i < itemCount; i++)
        {
            int armedIndex = 1 + (i * 2);
            events[armedIndex].Should().Be("armed", "item {0} must be preceded by a timer re-arm", i);
            events[armedIndex + 1].Should().Be($"item{i}");
        }
    }

    [Fact]
    public async Task UnrelatedRpcException_Propagates()
    {
        Func<Task> act = () => WorkItemStreamConsumer.ConsumeAsync(
            openStream: (_, _) => ThrowingStream(new RpcException(new Status(StatusCode.Unavailable, "boom"))),
            silentDisconnectTimeout: TimeSpan.FromSeconds(5),
            onItem: _ => { },
            onFirstMessage: null,
            cancellation: CancellationToken.None);

        await act.Should().ThrowAsync<RpcException>().Where(e => e.StatusCode == StatusCode.Unavailable);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NonPositiveSilentDisconnectTimeout_OnlyShutdownEndsLoop(int timeoutMilliseconds)
    {
        // Arrange
        using CancellationTokenSource outer = new();
        outer.CancelAfter(ShortTimeout);

        // Act
        WorkItemStreamResult result = await WorkItemStreamConsumer.ConsumeAsync(
            openStream: (ct, _) => HangingStream(ct, throwAsRpc: false),
            silentDisconnectTimeout: TimeSpan.FromMilliseconds(timeoutMilliseconds),
            onItem: _ => { },
            onFirstMessage: null,
            cancellation: outer.Token);

        // Assert
        result.Outcome.Should().Be(WorkItemStreamOutcome.Shutdown);
    }

#pragma warning disable CS1998 // Async method lacks 'await' operators
    static P.WorkItem OpeningPing(TimeSpan? interval = null) => new()
    {
        HealthPing = new P.HealthPing
        {
            HeartbeatToken = "live",
            HeartbeatInterval = Google.Protobuf.WellKnownTypes.Duration.FromTimeSpan(interval ?? TimeSpan.FromSeconds(30)),
        },
    };

    static async IAsyncEnumerable<P.WorkItem> StreamWithReceipts(Action observe, bool yieldHealthyItem)
    {
        observe();
        observe();
        if (yieldHealthyItem)
        {
            yield return new P.WorkItem { HealthPing = new P.HealthPing() };
        }
    }

    static async IAsyncEnumerable<P.WorkItem> EmptyStream()
    {
        yield break;
    }

    static async IAsyncEnumerable<P.WorkItem> StreamOf(params P.WorkItem[] items)
    {
        foreach (P.WorkItem item in items)
        {
            yield return item;
        }
    }

    static IAsyncEnumerable<P.WorkItem> ThrowingStream(Exception ex) => new ThrowingAsyncEnumerable(ex);
#pragma warning restore CS1998

    static async IAsyncEnumerable<P.WorkItem> HangingStream(
        [EnumeratorCancellation] CancellationToken ct,
        bool throwAsRpc)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) when (throwAsRpc)
        {
            // Mimic grpc-dotnet's default surface shape for linked-token cancellation.
            throw new RpcException(new Status(StatusCode.Cancelled, "stream cancelled"));
        }

        yield break;
    }

    sealed class ThrowingAsyncEnumerable : IAsyncEnumerable<P.WorkItem>, IAsyncEnumerator<P.WorkItem>
    {
        readonly Exception exception;

        public ThrowingAsyncEnumerable(Exception exception)
        {
            this.exception = exception;
        }

        public P.WorkItem Current => throw new InvalidOperationException("No current item is available for a throwing stream.");

        public IAsyncEnumerator<P.WorkItem> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask DisposeAsync() => default;

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromException<bool>(this.exception);
    }
}
