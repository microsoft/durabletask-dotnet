// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net.Sockets;
using Azure.Storage.Blobs;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Microsoft.DurableTask.AzureBlobStorage.Tests;

/// <summary>
/// Live integration tests against local Azurite (<c>UseDevelopmentStorage=true</c>).
/// Tests execute when Azurite Blob service is listening on <c>127.0.0.1:10000</c> and return early otherwise.
/// </summary>
public class AzuriteIntegrationTests
{
    const string AzuriteConnectionString = "UseDevelopmentStorage=true";

    static readonly BlobClientOptions AzuriteClientOptions = new(BlobClientOptions.ServiceVersion.V2023_11_03);

    static async Task<bool> IsAzuriteAvailableAsync()
    {
        bool required = string.Equals(
            Environment.GetEnvironmentVariable("REQUIRE_AZURITE"),
            "true",
            StringComparison.OrdinalIgnoreCase);

        try
        {
            using TcpClient tcp = new();
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync("127.0.0.1", 10000, cts.Token);

            BlobServiceClient serviceClient = new(AzuriteConnectionString, AzuriteClientOptions);
            if (!serviceClient.Uri.IsLoopback || serviceClient.AccountName != "devstoreaccount1")
            {
                return false;
            }

            await serviceClient.GetPropertiesAsync(cts.Token);
            return true;
        }
        catch when (!required)
        {
            return false;
        }
    }

    static string NewTestContainerName() => $"dtblobtest{Guid.NewGuid():N}"[..32];

    static async Task DeleteContainerAsync(string containerName)
    {
        BlobContainerClient container = new(AzuriteConnectionString, containerName, AzuriteClientOptions);
        await container.DeleteIfExistsAsync();
    }

    [Fact]
    public async Task Azurite_EndToEndWorkflowContinueAsNewAndMetadataQueries()
    {
        if (!await IsAzuriteAvailableAsync())
        {
            return;
        }

        string containerName = NewTestContainerName();
        try
        {
            using IHost host = Host.CreateDefaultBuilder()
                .ConfigureServices(services =>
                {
                    services.AddAzureBlobDurableTask(
                        storage =>
                        {
                            storage.ConnectionString = AzuriteConnectionString;
                            storage.ContainerName = containerName;
                        },
                        tasks =>
                        {
                            tasks.AddOrchestratorFunc<int, string>("AzuriteChain", async (ctx, count) =>
                            {
                                string v = await ctx.CallActivityAsync<string>("Echo", $"iter-{count}");
                                if (count < 2)
                                {
                                    ctx.ContinueAsNew(count + 1);
                                    return v;
                                }

                                return v;
                            });
                            tasks.AddActivityFunc<string, string>("Echo", (_, s) => s.ToUpperInvariant());
                        });
                })
                .Build();

            await host.StartAsync();
            try
            {
                DurableTaskClient client = host.Services.GetRequiredService<DurableTaskClient>();

                // Act
                string instanceId = await client.ScheduleNewOrchestrationInstanceAsync(
                    "AzuriteChain",
                    0,
                    new StartOrchestrationOptions
                    {
                        InstanceId = "az-chain-1",
                        Tags = new Dictionary<string, string> { ["env"] = "azurite" },
                    });

                OrchestrationMetadata completed = await client.WaitForInstanceCompletionAsync(
                    instanceId,
                    getInputsAndOutputs: true);

                List<OrchestrationMetadata> listed = [];
                await foreach (OrchestrationMetadata item in client.GetAllInstancesAsync(
                    new OrchestrationQuery(
                        Statuses: [OrchestrationRuntimeStatus.Completed],
                        InstanceIdPrefix: "az-")))
                {
                    listed.Add(item);
                }

                // Assert
                Assert.Equal(OrchestrationRuntimeStatus.Completed, completed.RuntimeStatus);
                Assert.Equal("ITER-2", completed.ReadOutputAs<string>());
                Assert.Equal("azurite", completed.Tags["env"]);
                Assert.Single(listed);
                Assert.Equal(instanceId, listed[0].InstanceId);
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            await DeleteContainerAsync(containerName);
        }
    }

    [Fact]
    public async Task Azurite_Over4MiBChunkedAppendAndCrashRecovery()
    {
        if (!await IsAzuriteAvailableAsync())
        {
            return;
        }

        string containerName = NewTestContainerName();
        try
        {
            string largePayload = new('A', (4 * 1024 * 1024) + (256 * 1024)); // 4.25 MiB

            AzureBlobStorageOptions opts = new(AzuriteConnectionString, containerName);
            AzureOrchestrationBlobStore store1 = new(opts);

            await using (BlobTestHarness host1 = await BlobTestHarness.StartAsync(
                store1,
                tasks =>
                {
                    tasks.AddOrchestratorFunc<string, int>("LargeAzuriteOrch", async (ctx, input) =>
                    {
                        return await ctx.CallActivityAsync<int>("Len", input);
                    });
                    tasks.AddActivityFunc<string, int>("Len", (_, s) => s.Length);
                },
                configureOptions: o =>
                {
                    o.ConnectionString = AzuriteConnectionString;
                    o.ContainerName = containerName;
                }))
            {
                string largeId = await host1.Client.ScheduleNewOrchestrationInstanceAsync("LargeAzuriteOrch", largePayload);
                OrchestrationMetadata largeDone = await host1.Client.WaitForInstanceCompletionAsync(largeId, getInputsAndOutputs: true);
                Assert.Equal(OrchestrationRuntimeStatus.Completed, largeDone.RuntimeStatus);
                Assert.Equal(largePayload.Length, largeDone.ReadOutputAs<int>());
            }

            // Test rolling-restart / graceful recovery on Azurite with a waiting orchestration.
            AzureOrchestrationBlobStore store2 = new(opts);
            string waitingId;
            await using (BlobTestHarness workerA = await BlobTestHarness.StartAsync(
                store2,
                tasks =>
                {
                    tasks.AddOrchestratorFunc("RecoverAzurite", async ctx =>
                    {
                        return await ctx.WaitForExternalEvent<string>("Wake");
                    });
                },
                configureOptions: o =>
                {
                    o.ConnectionString = AzuriteConnectionString;
                    o.ContainerName = containerName;
                }))
            {
                waitingId = await workerA.Client.ScheduleNewOrchestrationInstanceAsync("RecoverAzurite");
                await workerA.Client.WaitForInstanceStartAsync(waitingId);
                await workerA.StopGracefullyAsync();
            }

            AzureOrchestrationBlobStore store3 = new(opts);
            await using BlobTestHarness workerB = await BlobTestHarness.StartAsync(
                store3,
                tasks =>
                {
                    tasks.AddOrchestratorFunc("RecoverAzurite", async ctx =>
                    {
                        return await ctx.WaitForExternalEvent<string>("Wake");
                    });
                },
                configureOptions: o =>
                {
                    o.ConnectionString = AzuriteConnectionString;
                    o.ContainerName = containerName;
                });

            await workerB.Client.RaiseEventAsync(waitingId, "Wake", "from-worker-b");
            OrchestrationMetadata recovered = await workerB.Client.WaitForInstanceCompletionAsync(waitingId, getInputsAndOutputs: true);

            Assert.Equal(OrchestrationRuntimeStatus.Completed, recovered.RuntimeStatus);
            Assert.Equal("from-worker-b", recovered.ReadOutputAs<string>());
        }
        finally
        {
            await DeleteContainerAsync(containerName);
        }
    }

    [Fact]
    public async Task Azurite_LeaseFencingAndAppendPositionGuard_EnforcedByStorage()
    {
        if (!await IsAzuriteAvailableAsync())
        {
            return;
        }

        string containerName = NewTestContainerName();
        try
        {
            AzureBlobStorageOptions opts = new(AzuriteConnectionString, containerName);
            AzureOrchestrationBlobStore store = new(opts);
            await store.EnsureContainerExistsAsync(CancellationToken.None);

            string blobName = BlobNaming.InstanceBlobName("lease-fence-1");
            await store.CreateAppendBlobAsync(
                blobName,
                new Dictionary<string, string> { ["status"] = "Running" },
                leaseId: null,
                ifNoneMatch: true,
                CancellationToken.None);

            string? leaseId = await store.TryAcquireLeaseAsync(blobName, TimeSpan.FromSeconds(15), null, CancellationToken.None);
            Assert.NotNull(leaseId);

            // Second acquire must return null while lease is active.
            string? contested = await store.TryAcquireLeaseAsync(blobName, TimeSpan.FromSeconds(15), null, CancellationToken.None);
            Assert.Null(contested);

            // Wrong lease ID must be fenced.
            byte[] payload = "hello\n"u8.ToArray();
            await Assert.ThrowsAsync<BlobLeaseFencedException>(() =>
                store.AppendBytesAsync(blobName, payload, Guid.NewGuid().ToString("D"), 0, 4096, CancellationToken.None));

            // Correct lease + offset 0 succeeds.
            long nextOffset = await store.AppendBytesAsync(blobName, payload, leaseId!, 0, 4096, CancellationToken.None);
            Assert.Equal(payload.Length, nextOffset);

            // Stale append offset (0 instead of nextOffset) must be fenced by IfAppendPositionEqual.
            await Assert.ThrowsAsync<BlobLeaseFencedException>(() =>
                store.AppendBytesAsync(blobName, payload, leaseId!, 0, 4096, CancellationToken.None));

            // Renew and release succeed cleanly.
            Assert.True(await store.RenewLeaseAsync(blobName, leaseId!, CancellationToken.None));
            await store.ReleaseLeaseAsync(blobName, leaseId!, CancellationToken.None);

            // After release, another holder can acquire immediately.
            string? nextHolder = await store.TryAcquireLeaseAsync(blobName, TimeSpan.FromSeconds(15), null, CancellationToken.None);
            Assert.NotNull(nextHolder);
            await store.ReleaseLeaseAsync(blobName, nextHolder!, CancellationToken.None);
        }
        finally
        {
            await DeleteContainerAsync(containerName);
        }
    }
}
