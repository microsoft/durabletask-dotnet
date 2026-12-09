// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Google.Protobuf;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Actions;
using Microsoft.DurableTask.Worker.Entities;
using P = Microsoft.DurableTask.Protobuf;

namespace Microsoft.DurableTask.Worker.Grpc.Tests;

public class ProtoUtilsEntityActionTests
{
    static readonly DateTimeOffset ScheduledTime = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    static readonly DateTimeOffset RequestTime = new(2029, 1, 2, 3, 4, 5, TimeSpan.Zero);
    const string TraceParent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01";
    const string TraceState = "vendor=value";

    [Fact]
    public void ToProtobuf_StartNewOrchestrationEntityAction_PreservesTagsAndExistingFields()
    {
        // Arrange
        Dictionary<string, string> tags = new()
        {
            ["owner"] = "entity",
            ["\u6807\u7b7e"] = "\u4f60\u597d \ud83c\udf0d",
            ["empty"] = string.Empty,
            [string.Empty] = "empty-key",
        };
        EntityBatchResult batchResult = new(
            EntityState: null,
            Results: [],
            Actions:
            [
                new StartNewOrchestrationEntityAction(
                    InstanceId: "child",
                    Name: "Child",
                    Version: "v2",
                    Input: "\"input\"",
                    Tags: tags,
                    ScheduledStartTime: ScheduledTime,
                    RequestTime: RequestTime,
                    ParentTraceContext: new TraceContext(TraceParent, TraceState)),
            ]);

        // Act
        P.EntityBatchResult converted = batchResult.ToProtobuf();
        tags.Clear();
        P.StartNewOrchestrationAction wire = P.EntityBatchResult.Parser
            .ParseFrom(converted.ToByteArray())
            .Actions[0]
            .StartNewOrchestration;

        // Assert
        wire.Tags.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["owner"] = "entity",
            ["\u6807\u7b7e"] = "\u4f60\u597d \ud83c\udf0d",
            ["empty"] = string.Empty,
            [string.Empty] = "empty-key",
        });
        Assert.Equal("child", wire.InstanceId);
        Assert.Equal("Child", wire.Name);
        Assert.Equal("v2", wire.Version);
        Assert.Equal("\"input\"", wire.Input);
        Assert.Equal(ScheduledTime, wire.ScheduledTime.ToDateTimeOffset());
        Assert.Equal(RequestTime, wire.RequestTime.ToDateTimeOffset());
        Assert.Equal(TraceParent, wire.ParentTraceContext.TraceParent);
        Assert.Equal(TraceState, wire.ParentTraceContext.TraceState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConstructOrchestratorResponse_TerminalCleanup_IsCompleteAndIdempotent(bool trackLocks)
    {
        // Arrange
        const string InstanceId = "instance";
        const string CriticalSectionId = "11111111-1111-1111-1111-111111111111";
        const int CompletionId = 42;
        string[] entities = ["@counter@one", "@counter@two"];
        WorkerProtoUtils.EntityLockTracker? tracker = trackLocks ? new(InstanceId) : null;
        tracker?.TrackLockRequest(CriticalSectionId, entities);

        CompleteOrchestrationAction completion = new(
            CompletionId,
            OrchestrationRuntimeStatus.Completed,
            Result: "result");

        // Act
        P.OrchestratorResponse response = WorkerProtoUtils.ConstructOrchestratorResponse(
            InstanceId,
            "execution",
            customStatus: null,
            actions: [completion],
            completionToken: "completion-token",
            lockTracker: tracker,
            orchestrationActivity: null);
        P.OrchestratorResponse converted = response.Clone();
        tracker?.InsertMissingUnlocks(response, response.Actions.Last());

        // Assert
        int expectedUnlocks = trackLocks ? entities.Length : 0;
        converted.Actions.Should().HaveCount(expectedUnlocks + 1);
        converted.Actions.Should().OnlyContain(action => action.Id == CompletionId);
        converted.Actions.Last().CompleteOrchestration.OrchestrationStatus.Should().Be(P.OrchestrationStatus.Completed);
        converted.Actions.Last().CompleteOrchestration.Result.Should().Be("result");
        P.EntityUnlockSentEvent[] unlocks = converted.Actions.Take(expectedUnlocks)
            .Select(action => Assert.IsType<P.EntityUnlockSentEvent>(action.SendEntityMessage?.EntityUnlockSent))
            .ToArray();
        unlocks.Select(unlock => unlock.TargetInstanceId).Should().Equal(entities.Take(expectedUnlocks));
        foreach (P.EntityUnlockSentEvent unlock in unlocks)
        {
            unlock.CriticalSectionId.Should().Be(CriticalSectionId);
            unlock.ParentInstanceId.Should().Be(InstanceId);
        }

        converted.CompletionToken.Should().Be("completion-token");
        response.Should().Be(converted);
    }

    [Fact]
    public void StartNewOrchestrationAction_Tags_UsesCanonicalOptionalMapField()
    {
        // Arrange
        Google.Protobuf.Reflection.MessageDescriptor descriptor = P.StartNewOrchestrationAction.Descriptor;

        // Act
        Google.Protobuf.Reflection.FieldDescriptor field = descriptor.FindFieldByName("tags");

        // Assert
        Assert.Equal(8, field.FieldNumber);
        Assert.True(field.IsMap);
        Assert.Equal(Google.Protobuf.Reflection.FieldType.String, field.MessageType.FindFieldByNumber(1).FieldType);
        Assert.Equal(Google.Protobuf.Reflection.FieldType.String, field.MessageType.FindFieldByNumber(2).FieldType);
        Assert.Empty(new P.StartNewOrchestrationAction().ToByteArray());
    }
}
