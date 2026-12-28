// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using DurableTask.Core.Entities;
using DurableTask.Core.Entities.OperationFormat;
using Microsoft.DurableTask.Converters;
using Microsoft.DurableTask.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.DurableTask.Worker.Shims;

public class TaskEntityShimTests
{
    [Theory]
    [InlineData(100, false)]
    [InlineData(101, true)]
    public async Task SignalEntity_LongInstanceId_LogsWarning(int instanceIdLength, bool expectWarning)
    {
        // Arrange
        EntityInstanceId target = new("target", new string('k', instanceIdLength - "@target@".Length));
        TestLogger logger = new();
        TaskEntityShim shim = new(
            new JsonDataConverter(), new SignalingEntity(target), new EntityId("source", "0"), logger);
        EntityBatchRequest request = new()
        {
            InstanceId = "@source@0",
            Operations = [new OperationRequest { Id = Guid.NewGuid(), Operation = "signal" }],
        };

        // Act
        EntityBatchResult result = await shim.ExecuteOperationBatchAsync(request);

        // Assert
        result.Actions.Should().ContainSingle()
            .Which.Should().BeOfType<SendSignalOperationAction>()
            .Which.InstanceId.Should().Be(target.ToString());
        logger.Logs.Where(l => l.Level == LogLevel.Warning && l.Message.Contains(target.ToString()))
            .Should().HaveCount(expectWarning ? 1 : 0);
    }

    sealed class SignalingEntity(EntityInstanceId target) : ITaskEntity
    {
        public ValueTask<object?> RunAsync(TaskEntityOperation operation)
        {
            operation.Context.SignalEntity(target, "op");
            return new ValueTask<object?>((object?)null);
        }
    }
}
