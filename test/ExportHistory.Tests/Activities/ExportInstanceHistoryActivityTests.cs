// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Converters;
using Microsoft.Extensions.Options;
using Moq;

namespace Microsoft.DurableTask.ExportHistory.Tests.Activities;

public class ExportInstanceHistoryActivityTests
{
    [Theory]
    [InlineData(null, "archive", "orders/../2026/", false)]
    [InlineData(false, "archive", "orders/../2026/", false)]
    [InlineData(true, "archive", "orders/../2026/", true)]
    [InlineData(true, "archive", "orders%2F%2e%2E%5c2026", true)]
    [InlineData(true, @".\archive", null, true)]
    [InlineData(true, "archive", "orders/2026/v1.2/.folder/", false)]
    public async Task RunAsync_QueuedRequest_UsesWorkerSetting(
        bool? rejectRelativePathSegments, string container, string? prefix, bool expectRejection)
    {
        // Arrange
        var storageOptions = new ExportHistoryStorageOptions();
        if (rejectRelativePathSegments is bool enabled)
        {
            storageOptions.RejectRelativePathSegments = enabled;
        }

        var client = new Mock<DurableTaskClient>("test");
        var activity = new ExportInstanceHistoryActivity(
            client.Object,
            new TestLogger<ExportInstanceHistoryActivity>(),
            new OptionsWrapper<ExportHistoryStorageOptions>(storageOptions));
        string? json = JsonDataConverter.Default.Serialize(new
        {
            InstanceId = "order-1",
            Destination = new { Container = container, Prefix = prefix },
            Format = ExportFormat.Default,
        });
        ExportRequest request = JsonDataConverter.Default.Deserialize<ExportRequest>(json)!;

        // Act
        ExportResult result = await activity.RunAsync(Mock.Of<TaskActivityContext>(), request);

        // Assert
        if (expectRejection)
        {
            result.Success.Should().BeFalse();
            result.Error.Should().Contain("path segments");
            client.VerifyNoOtherCalls();
        }
        else
        {
            client.Verify(c => c.GetInstanceAsync(request.InstanceId, true, CancellationToken.None), Times.Once);
        }
    }
}
