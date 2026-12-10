// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Azure.Core;
using Azure.Identity;
using Microsoft.DurableTask.AzureBlobStorage.Serialization;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

public class SerializationAndOptionsTests
{
    [Fact]
    public void NdjsonSerializer_RoundTripsAllCoreHistoryEventsAndFailureDetails()
    {
        // Arrange
        DateTimeOffset now = new(2026, 12, 8, 18, 30, 0, TimeSpan.Zero);
        TaskFailureDetails inner = new(
            "System.ArgumentException",
            "Bad arg",
            "at Inner()",
            InnerFailure: null,
            Properties: new Dictionary<string, object?> { ["code"] = 42, ["flag"] = true },
            IsNonRetriable: false);
        TaskFailureDetails outer = new(
            "System.InvalidOperationException",
            "Outer boom",
            "at Outer()",
            InnerFailure: inner,
            Properties: new Dictionary<string, object?> { ["detail"] = "abc" },
            IsNonRetriable: true);

        List<HistoryEvent> events =
        [
            new OrchestratorStartedEvent(-1, now),
            new ExecutionStartedEvent(
                -1,
                now,
                "MyOrch",
                Version: "1.2",
                Input: "\"hello\"",
                OrchestrationInstance: new OrchestrationInstance("inst-1", "exec-1"),
                ParentInstance: new ParentInstanceInfo(3, "ParentOrch", "1.0", new OrchestrationInstance("parent-1", "pexec-1")),
                ScheduledStartTimestamp: now.AddMinutes(5),
                ParentTraceContext: new TraceContext("00-abc-def-01", "vendor=1"),
                OrchestrationSpanId: "span-1",
                Tags: new Dictionary<string, string> { ["env"] = "prod" }),
            new TaskScheduledEvent(0, now, "Act1", "1.0", "\"in\"", new TraceContext("00-111-222-01"), new Dictionary<string, string> { ["k"] = "v" }),
            new TaskCompletedEvent(-1, now, 0, "\"out\""),
            new TaskFailedEvent(-1, now, 1, outer),
            new SubOrchestrationInstanceCreatedEvent(2, now, "child-1", "Child", "1.0", "123"),
            new SubOrchestrationInstanceCompletedEvent(-1, now, 2, "456"),
            new SubOrchestrationInstanceFailedEvent(-1, now, 3, outer),
            new TimerCreatedEvent(4, now, now.AddSeconds(30)),
            new TimerFiredEvent(-1, now.AddSeconds(30), now.AddSeconds(30), 4),
            new EventSentEvent(5, now, "other-1", "Ping", "\"data\""),
            new EventRaisedEvent(-1, now, "Approved", "true"),
            new ExecutionSuspendedEvent(-1, now, "maintenance"),
            new ExecutionResumedEvent(-1, now, "done"),
            new ExecutionTerminatedEvent(-1, now, "\"stop\"", Recurse: true),
            new ContinueAsNewEvent(6, now, "\"next\""),
            new ExecutionCompletedEvent(7, now, OrchestrationRuntimeStatus.Failed, "Outer boom", outer),
            new OrchestratorCompletedEvent(-1, now),
        ];

        HistoryLogBatch batch = new(events, CustomStatus: "\"step-2\"", HasCustomStatusUpdate: true);

        // Act
        ReadOnlyMemory<byte> bytes = NdjsonHistoryLogSerializer.Default.Serialize(batch);
        IReadOnlyList<HistoryLogBatch> roundTripped = NdjsonHistoryLogSerializer.Default.Deserialize(bytes, out bool hasTruncatedTail);

        // Assert
        Assert.False(hasTruncatedTail);
        Assert.Single(roundTripped);
        HistoryLogBatch actual = roundTripped[0];
        Assert.True(actual.HasCustomStatusUpdate);
        Assert.Equal("\"step-2\"", actual.CustomStatus);
        Assert.Equal(events.Count, actual.Events.Count);

        ExecutionStartedEvent started = Assert.IsType<ExecutionStartedEvent>(actual.Events[1]);
        Assert.Equal("MyOrch", started.Name);
        Assert.Equal("1.2", started.Version);
        Assert.Equal("inst-1", started.OrchestrationInstance?.InstanceId);
        Assert.Equal("exec-1", started.OrchestrationInstance?.ExecutionId);
        Assert.Equal("parent-1", started.ParentInstance?.OrchestrationInstance?.InstanceId);
        Assert.Equal("prod", started.Tags?["env"]);

        TaskFailedEvent failed = Assert.IsType<TaskFailedEvent>(actual.Events[4]);
        Assert.NotNull(failed.FailureDetails);
        Assert.True(failed.FailureDetails!.IsNonRetriable);
        Assert.Equal("System.InvalidOperationException", failed.FailureDetails.ErrorType);
        Assert.Equal("abc", failed.FailureDetails.Properties?["detail"]);
        Assert.Equal("System.ArgumentException", failed.FailureDetails.InnerFailure?.ErrorType);
        Assert.Equal(42, failed.FailureDetails.InnerFailure?.Properties?["code"]);
    }

    [Fact]
    public void NdjsonSerializer_DetectsAndRecoversTruncatedTail_WhileRejectingMidLogCorruption()
    {
        // Arrange
        DateTimeOffset now = DateTimeOffset.UtcNow;
        HistoryLogBatch b1 = new([new OrchestratorStartedEvent(-1, now), new OrchestratorCompletedEvent(-1, now)]);
        HistoryLogBatch b2 = new([new OrchestratorStartedEvent(-1, now), new EventRaisedEvent(-1, now, "E", "\"payload\"")]);

        byte[] line1 = NdjsonHistoryLogSerializer.Default.Serialize(b1).ToArray();
        byte[] line2 = NdjsonHistoryLogSerializer.Default.Serialize(b2).ToArray();
        byte[] truncatedLine2 = line2[..(line2.Length / 2)];

        // Simulate crash mid-chunk leaving truncated bytes without trailing newline.
        byte[] crashedLog = [.. line1, .. truncatedLine2];

        // Act 1: deserialize crashed log
        IReadOnlyList<HistoryLogBatch> recovered = NdjsonHistoryLogSerializer.Default.Deserialize(crashedLog, out bool hasTruncatedTail);

        // Assert 1
        Assert.True(hasTruncatedTail);
        Assert.Single(recovered);

        // Act 2: append recovery marker followed by valid batch 2
        byte[] marker = NdjsonHistoryLogSerializer.Default.GetTruncatedTailRecoveryMarker().ToArray();
        byte[] healedLog = [.. crashedLog, .. marker, .. line2];
        IReadOnlyList<HistoryLogBatch> afterHeal = NdjsonHistoryLogSerializer.Default.Deserialize(healedLog, out bool healedTruncated);

        // Assert 2
        Assert.False(healedTruncated);
        Assert.Equal(2, afterHeal.Count);

        // Act 3: mid-log corruption without recovery marker must still throw InvalidDataException
        byte[] corruptMidLog = [.. line1, .. Encoding.UTF8.GetBytes("{corrupt\n"), .. line2];
        Assert.Throws<InvalidDataException>(() => NdjsonHistoryLogSerializer.Default.Deserialize(corruptMidLog, out _));

        // Act 4: a complete JSON object whose newline was missing before recovery appended the abort marker
        // must still be discarded as aborted when followed by {"aborted":true}.
        byte[] line1NoNewline = line1[..^1];
        byte[] abortedBoundary = [.. line1NoNewline, .. NdjsonHistoryLogSerializer.Default.GetTruncatedTailRecoveryMarker().ToArray(), .. line2];
        IReadOnlyList<HistoryLogBatch> afterBoundary = NdjsonHistoryLogSerializer.Default.Deserialize(abortedBoundary, out bool boundaryTruncated);
        Assert.False(boundaryTruncated);
        Assert.Single(afterBoundary);
        Assert.IsType<EventRaisedEvent>(afterBoundary[0].Events[1]);
    }

    [Fact]
    public void BlobNaming_EncodesNonBmpUnicodeDistinctlyAndRejectsUnpairedSurrogates()
    {
        // Arrange
        string id1 = "order-\U0001F600";
        string id2 = "order-\U0001F525";
        string trailingDotId = "abc.";
        string jsonlId = "report.jsonl";

        // Act
        string blob1 = Storage.BlobNaming.InstanceBlobName(id1);
        string blob2 = Storage.BlobNaming.InstanceBlobName(id2);
        string decoded1 = Storage.BlobNaming.DecodeInstanceIdFromBlobName(blob1, Storage.BlobNaming.InstancesPrefix, ".jsonl");
        string decoded2 = Storage.BlobNaming.DecodeInstanceIdFromBlobName(blob2, Storage.BlobNaming.InstancesPrefix, ".jsonl");
        string dotBlob = Storage.BlobNaming.InstanceBlobName(trailingDotId);
        string dotPrefix = Storage.BlobNaming.InstancePrefixFilter(trailingDotId);
        string jsonlBlob = Storage.BlobNaming.InstanceBlobName(jsonlId);
        string decodedJsonl = Storage.BlobNaming.DecodeInstanceIdFromBlobName(jsonlBlob, Storage.BlobNaming.InstancesPrefix, ".jsonl");

        // Assert
        Assert.EndsWith(".jsonl", blob1, StringComparison.Ordinal);
        Assert.EndsWith(".jsonl", blob2, StringComparison.Ordinal);
        Assert.NotEqual(blob1, blob2);
        Assert.Equal(id1, decoded1);
        Assert.Equal(id2, decoded2);
        Assert.StartsWith(dotPrefix, dotBlob, StringComparison.Ordinal);
        Assert.Equal(trailingDotId, Storage.BlobNaming.DecodeInstanceIdFromBlobName(dotBlob, Storage.BlobNaming.InstancesPrefix, ".jsonl"));
        Assert.Equal("instances/report.jsonl.jsonl", jsonlBlob);
        Assert.Equal(jsonlId, decodedJsonl);
        Assert.Throws<ArgumentException>(() => Storage.BlobNaming.ValidateInstanceId("bad-\uD800-id"));
        Assert.Throws<ArgumentException>(() => Storage.BlobNaming.ValidateFileExtension("jsonl"));
        Assert.Throws<ArgumentException>(() => Storage.BlobNaming.ValidateFileExtension(".bad/ext"));
        Assert.Throws<ArgumentException>(() => Storage.BlobNaming.ValidateFileExtension(".bad..ext"));
        Assert.Throws<ArgumentException>(() => Storage.BlobNaming.ValidateContentType("   "));
        Assert.Throws<ArgumentException>(() => Storage.BlobNaming.ValidateContentType("text/plain\r\nX-Injected: 1"));
    }

    [Fact]
    public async Task DefaultNdjsonSerializer_UsesJsonlExtensionAndNdjsonContentType()
    {
        // Arrange
        InMemoryOrchestrationBlobStore store = new();
        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("Hello", (_, input) => Task.FromResult($"hi-{input}"));
            });

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync(
            "Hello",
            "world",
            new StartOrchestrationOptions { InstanceId = "order-42" });
        OrchestrationMetadata result = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal(".jsonl", NdjsonHistoryLogSerializer.Default.FileExtension);
        Assert.Equal("application/x-ndjson", NdjsonHistoryLogSerializer.Default.ContentType);
        Assert.True(store.BlobExists("instances/order-42.jsonl"));
        Assert.Equal("application/x-ndjson", store.GetContentType("instances/order-42.jsonl"));
    }

    [Fact]
    public async Task CustomHistoryLogSerializer_WorksEndToEnd()
    {
        // Arrange: a custom length-prefixed gzip binary frame serializer wrapping NDJSON.
        InMemoryOrchestrationBlobStore store = new();
        GzipFramedHistoryLogSerializer customSerializer = new();

        await using BlobTestHarness harness = await BlobTestHarness.StartAsync(
            store,
            tasks =>
            {
                tasks.AddOrchestratorFunc<string, string>("EchoOrch", async (ctx, input) =>
                {
                    return await ctx.CallActivityAsync<string>("Upper", input);
                });
                tasks.AddActivityFunc<string, string>("Upper", (_, input) => input.ToUpperInvariant());
            },
            configureOptions: opts => opts.HistoryLogSerializer = customSerializer);

        // Act
        string instanceId = await harness.Client.ScheduleNewOrchestrationInstanceAsync("EchoOrch", "custom-codec");
        OrchestrationMetadata result = await harness.Client.WaitForInstanceCompletionAsync(instanceId, getInputsAndOutputs: true);

        // Assert
        Assert.Equal(OrchestrationRuntimeStatus.Completed, result.RuntimeStatus);
        Assert.Equal("CUSTOM-CODEC", result.ReadOutputAs<string>());
        Assert.True(customSerializer.SerializeCalls >= 2);
        Assert.True(store.BlobExists($"instances/{instanceId}"));
        Assert.False(store.BlobExists($"instances/{instanceId}.jsonl"));
        Assert.Null(store.GetContentType($"instances/{instanceId}"));
    }

    [Fact]
    public void OptionsValidation_EnforcesAuthenticationContainerLeaseAndBlockLimits()
    {
        // Missing auth
        Assert.Throws<InvalidOperationException>(() => new AzureBlobStorageOptions().Validate());

        // Both connection string and AccountUri
        Assert.Throws<InvalidOperationException>(() => new AzureBlobStorageOptions
        {
            ConnectionString = "UseDevelopmentStorage=true",
            AccountUri = new Uri("https://example.blob.core.windows.net"),
        }.Validate());

        // Valid AccountUri + TokenCredential
        TokenCredential credential = new DefaultAzureCredential();
        AzureBlobStorageOptions identityOpts = new(new Uri("https://example.blob.core.windows.net"), credential, "my-hub-1");
        identityOpts.Validate();

        // Invalid container name
        Assert.Throws<ArgumentException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true", "Bad_Name").Validate());

        // Invalid lease duration
        Assert.Throws<ArgumentOutOfRangeException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true")
        {
            LeaseDuration = TimeSpan.FromSeconds(10),
        }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true")
        {
            LeaseDuration = TimeSpan.FromMilliseconds(15_500),
        }.Validate());

        // Invalid max append block size
        Assert.Throws<ArgumentOutOfRangeException>(() => new AzureBlobStorageOptions("UseDevelopmentStorage=true")
        {
            MaxAppendBlockSizeBytes = 5 * 1024 * 1024,
        }.Validate());
    }

    [Fact]
    public async Task DependencyInjection_SharesSingleBackendBetweenWorkerAndClient()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddLogging();
        services.AddAzureBlobDurableTask(
            storage =>
            {
                storage.AccountUri = new Uri("https://example.blob.core.windows.net");
                storage.Credential = new DefaultAzureCredential();
                storage.ContainerName = "di-test";
            },
            tasks => tasks.AddOrchestratorFunc("NoOp", _ => Task.FromResult("ok")));

        await using ServiceProvider provider = services.BuildServiceProvider();

        // Act
        AzureBlobBackendRegistry registry = provider.GetRequiredService<AzureBlobBackendRegistry>();
        DurableTaskClient client = provider.GetRequiredService<DurableTaskClient>();
        AzureBlobDurableTaskBackend backend1 = registry.GetOrCreate(string.Empty);
        AzureBlobDurableTaskBackend backend2 = registry.GetOrCreate(string.Empty);

        // Assert
        Assert.IsType<AzureBlobDurableTaskClient>(client);
        Assert.Same(backend1, backend2);
        Assert.Equal("di-test", backend1.Options.ContainerName);
    }

    sealed class GzipFramedHistoryLogSerializer : IHistoryLogSerializer
    {
        // Self-synchronizing frame magic + explicit abort/recovery marker so truncated multi-chunk writes resync cleanly (V10).
        static readonly byte[] FrameMagic = [(byte)'D', (byte)'T', (byte)'G', (byte)'Z', 0x01, 0xFE, 0x02, 0xFD];
        static readonly byte[] RecoveryMarker = [(byte)'D', (byte)'T', (byte)'R', (byte)'S', 0xFF, 0x00, 0xAA, 0x55];
        int serializeCalls;

        public int SerializeCalls => Volatile.Read(ref this.serializeCalls);

        public ReadOnlyMemory<byte> Serialize(HistoryLogBatch batch)
        {
            Interlocked.Increment(ref this.serializeCalls);
            ReadOnlyMemory<byte> raw = NdjsonHistoryLogSerializer.Default.Serialize(batch);
            using MemoryStream compressed = new();
            using (GZipStream gz = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(raw.Span);
            }

            byte[] payload = compressed.ToArray();
            byte[] framed = new byte[FrameMagic.Length + 4 + payload.Length];
            FrameMagic.CopyTo(framed, 0);
            BinaryPrimitives.WriteInt32LittleEndian(framed.AsSpan(FrameMagic.Length, 4), payload.Length);
            payload.CopyTo(framed.AsSpan(FrameMagic.Length + 4));
            return framed;
        }

        public ReadOnlyMemory<byte> GetTruncatedTailRecoveryMarker() => RecoveryMarker;

        public IReadOnlyList<HistoryLogBatch> Deserialize(ReadOnlyMemory<byte> data)
            => this.Deserialize(data, out _);

        public IReadOnlyList<HistoryLogBatch> Deserialize(ReadOnlyMemory<byte> data, out bool hasTruncatedTail)
        {
            hasTruncatedTail = false;
            List<HistoryLogBatch> results = [];
            ReadOnlySpan<byte> span = data.Span;
            int offset = 0;

            while (offset < span.Length)
            {
                if (span.Length - offset < FrameMagic.Length + 4 || !span.Slice(offset, FrameMagic.Length).SequenceEqual(FrameMagic))
                {
                    int nextRecovery = span.Slice(offset).IndexOf(RecoveryMarker);
                    if (nextRecovery >= 0)
                    {
                        offset += nextRecovery + RecoveryMarker.Length;
                        continue;
                    }

                    hasTruncatedTail = true;
                    break;
                }

                int length = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset + FrameMagic.Length, 4));
                int payloadStart = offset + FrameMagic.Length + 4;
                int frameEnd = payloadStart + length;

                // Check whether a recovery marker interrupts this partial frame (spanning past frameEnd when <8 bytes were missing!).
                int markerSearchLen = Math.Min(span.Length - payloadStart, length + RecoveryMarker.Length - 1);
                int embeddedRecovery = markerSearchLen >= RecoveryMarker.Length
                    ? span.Slice(payloadStart, markerSearchLen).IndexOf(RecoveryMarker)
                    : -1;
                if (embeddedRecovery >= 0)
                {
                    offset = payloadStart + embeddedRecovery + RecoveryMarker.Length;
                    continue;
                }

                if (length < 0 || frameEnd > span.Length)
                {
                    hasTruncatedTail = true;
                    break;
                }

                using MemoryStream input = new(data.Slice(payloadStart, length).ToArray());
                using GZipStream gz = new(input, CompressionMode.Decompress);
                using MemoryStream output = new();
                gz.CopyTo(output);
                results.AddRange(NdjsonHistoryLogSerializer.Default.Deserialize(output.ToArray()));
                offset = frameEnd;
            }

            return results;
        }
    }
}
