// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net.Sockets;
using Azure.Storage.Blobs;
using Microsoft.DurableTask.AzureBlobStorage.Storage;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Entities;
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

                BlobContainerClient verifyContainer = new(AzuriteConnectionString, containerName, AzuriteClientOptions);
                BlobClient instanceBlob = verifyContainer.GetBlobClient("instances/az-chain-1.jsonl");
                Azure.Response<Azure.Storage.Blobs.Models.BlobProperties> blobProps = await instanceBlob.GetPropertiesAsync();
                Assert.Equal("application/x-ndjson", blobProps.Value.ContentType);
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
            BlobWriteResult created = await store.CreateAppendBlobAsync(
                blobName,
                new Dictionary<string, string> { ["status"] = "Running" },
                expectedETag: null,
                ifNoneMatch: true,
                CancellationToken.None);

            // Wrong ETag must be fenced.
            byte[] payload = "hello\n"u8.ToArray();
            await Assert.ThrowsAsync<BlobLeaseFencedException>(() =>
                store.AppendBytesAsync(blobName, payload, "\"0xDEADBEEF\"", 0, 4096, CancellationToken.None));

            // Correct ETag + offset 0 succeeds.
            BlobWriteResult appended = await store.AppendBytesAsync(blobName, payload, created.ETag, 0, 4096, CancellationToken.None);
            Assert.Equal(payload.Length, appended.ContentLength);
            Assert.Equal(1, appended.CommittedBlockCount);

            // Stale ETag or stale append offset must be fenced.
            await Assert.ThrowsAsync<BlobLeaseFencedException>(() =>
                store.AppendBytesAsync(blobName, payload, created.ETag, appended.ContentLength, 4096, CancellationToken.None));
            await Assert.ThrowsAsync<BlobLeaseFencedException>(() =>
                store.AppendBytesAsync(blobName, payload, appended.ETag, 0, 4096, CancellationToken.None));

            // Partition blob lease acquire/renew/release work cleanly.
            string partBlob = BlobNaming.PartitionBlobName(0);
            await store.UploadBlockBlobAsync(partBlob, ReadOnlyMemory<byte>.Empty, null, ifNoneMatch: true, CancellationToken.None);
            string? leaseId = await store.TryAcquireLeaseAsync(partBlob, TimeSpan.FromSeconds(15), null, CancellationToken.None);
            Assert.NotNull(leaseId);
            Assert.Null(await store.TryAcquireLeaseAsync(partBlob, TimeSpan.FromSeconds(15), null, CancellationToken.None));
            Assert.True(await store.RenewLeaseAsync(partBlob, leaseId!, CancellationToken.None));
            await store.ReleaseLeaseAsync(partBlob, leaseId!, CancellationToken.None);
            string? nextHolder = await store.TryAcquireLeaseAsync(partBlob, TimeSpan.FromSeconds(15), null, CancellationToken.None);
            Assert.NotNull(nextHolder);
            await store.ReleaseLeaseAsync(partBlob, nextHolder!, CancellationToken.None);

            // R08 regression test: conditional create (ifNoneMatch: true) on an existing blob MUST throw
            // BlobAlreadyExistsException (not BlobLeaseFencedException on HTTP 412 ConditionNotMet).
            await Assert.ThrowsAsync<BlobAlreadyExistsException>(() =>
                store.UploadBlockBlobAsync(partBlob, ReadOnlyMemory<byte>.Empty, null, ifNoneMatch: true, CancellationToken.None));
        }
        finally
        {
            await DeleteContainerAsync(containerName);
        }
    }

    [Fact]
    public async Task Azurite_AutoPurge_StampsExpiresAtAndDeletesExpiredInstances()
    {
        if (!await IsAzuriteAvailableAsync())
        {
            return;
        }

        string containerName = NewTestContainerName();
        try
        {
            // Arrange: Start host with short CompletedTimeToLive and retained FailedTimeToLive.
            using IHost host = Host.CreateDefaultBuilder()
                .ConfigureServices(services =>
                {
                    services.AddAzureBlobDurableTask(
                        storage =>
                        {
                            storage.ConnectionString = AzuriteConnectionString;
                            storage.ContainerName = containerName;
                            storage.AutoPurge.CompletedTimeToLive = TimeSpan.FromMilliseconds(500);
                            storage.AutoPurge.FailedTimeToLive = Timeout.InfiniteTimeSpan;
                            storage.AutoPurge.InitialSweepDelay = TimeSpan.FromSeconds(1);
                            storage.AutoPurge.SweepInterval = TimeSpan.FromSeconds(2);
                        },
                        tasks =>
                        {
                            tasks.AddOrchestratorFunc("AzOk", _ => Task.FromResult("ok"));
                            tasks.AddOrchestratorFunc("AzFail", _ => Task.FromException<string>(new InvalidOperationException("err")));
                        });
                })
                .Build();

            await host.StartAsync();
            try
            {
                DurableTaskClient client = host.Services.GetRequiredService<DurableTaskClient>();
                BlobContainerClient container = new(AzuriteConnectionString, containerName, AzuriteClientOptions);

                // Act: Run a completed and a failed orchestration, plus seed an already-expired orphan blob
                // to verify the Partition 0 fallback sweep (including BlobItem.Properties.ETag) against live Azurite.
                string okId = await client.ScheduleNewOrchestrationInstanceAsync("AzOk");
                string failId = await client.ScheduleNewOrchestrationInstanceAsync("AzFail");

                await client.WaitForInstanceCompletionAsync(okId);
                await client.WaitForInstanceCompletionAsync(failId);

                string orphanBlobName = BlobNaming.InstanceBlobName("az-orphan-expired");
                AzureOrchestrationBlobStore rawStore = new(container);
                DateTimeOffset past = DateTimeOffset.UtcNow.AddMinutes(-5);
                await rawStore.CreateAppendBlobAsync(
                    orphanBlobName,
                    BlobNaming.CreateBlobMetadata(
                        "az-orphan-expired",
                        "AzOk",
                        string.Empty,
                        "exec-orphan",
                        OrchestrationRuntimeStatus.Completed,
                        past.AddMinutes(-1),
                        past,
                        tags: null,
                        epoch: 1,
                        expiresAt: past),
                    expectedETag: null,
                    ifNoneMatch: true,
                    CancellationToken.None);

                // Wait for both fast-path and fallback-sweep deletions to complete on Azurite.
                string okBlobName = BlobNaming.InstanceBlobName(okId);
                string failBlobName = BlobNaming.InstanceBlobName(failId);

                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (DateTime.UtcNow < deadline)
                {
                    bool okExists = await container.GetBlobClient(okBlobName).ExistsAsync();
                    bool orphanExists = await container.GetBlobClient(orphanBlobName).ExistsAsync();
                    if (!okExists && !orphanExists)
                    {
                        break;
                    }

                    await Task.Delay(100);
                }

                // Assert: Completed + orphaned expired blobs are gone; Failed blob remains without expiresat.
                Assert.False((await container.GetBlobClient(okBlobName).ExistsAsync()).Value);
                Assert.False((await container.GetBlobClient(orphanBlobName).ExistsAsync()).Value);
                Assert.True((await container.GetBlobClient(failBlobName).ExistsAsync()).Value);
                Assert.Null(await client.GetInstanceAsync(okId));

                Azure.Storage.Blobs.Models.BlobProperties failProps = await container.GetBlobClient(failBlobName).GetPropertiesAsync();
                Assert.False(failProps.Metadata.ContainsKey("expiresat"));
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
    public async Task Azurite_MultiWorker_EntitiesLockingAndFailover_ConservesBalanceAndCleansStorage()
    {
        if (!await IsAzuriteAvailableAsync())
        {
            return;
        }

        string containerName = NewTestContainerName();
        try
        {
            // Arrange: Two independent workers against live Azurite sharing 4 partitions.
            static void ConfigureTasks(DurableTaskRegistry tasks)
            {
                tasks.AddEntity<AzuriteAccountEntity>("Account");
                tasks.AddOrchestratorFunc<AzuriteTransfer, bool>("AzTransfer", async (ctx, req) =>
                {
                    EntityInstanceId a = new("Account", req.From);
                    EntityInstanceId b = new("Account", req.To);
                    await using (await ctx.Entities.LockEntitiesAsync(b, a))
                    {
                        await ctx.Entities.CallEntityAsync<int>(a, "Add", -req.Amount);
                        await ctx.Entities.CallEntityAsync<int>(b, "Add", req.Amount);
                        return true;
                    }
                });
            }

            AzureBlobStorageOptions opts1 = new(AzuriteConnectionString, containerName)
            {
                WorkerId = "az-w1",
                PartitionCount = 4,
                PartitionRebalanceInterval = TimeSpan.FromSeconds(1),
                InboxPollingInterval = TimeSpan.FromMilliseconds(30),
                EntityDedupeRetention = TimeSpan.Zero,
                IdleInstanceEvictionTimeout = TimeSpan.FromMilliseconds(50),
            };
            AzureBlobStorageOptions opts2 = new(AzuriteConnectionString, containerName)
            {
                WorkerId = "az-w2",
                PartitionCount = 4,
                PartitionRebalanceInterval = TimeSpan.FromSeconds(1),
                InboxPollingInterval = TimeSpan.FromMilliseconds(30),
                EntityDedupeRetention = TimeSpan.Zero,
                IdleInstanceEvictionTimeout = TimeSpan.FromMilliseconds(50),
            };

            AzureOrchestrationBlobStore store1 = new(opts1);
            AzureOrchestrationBlobStore store2 = new(opts2);

            BlobTestHarness worker1 = await BlobTestHarness.StartAsync(
                store1,
                ConfigureTasks,
                o =>
                {
                    o.ConnectionString = AzuriteConnectionString;
                    o.ContainerName = containerName;
                    o.WorkerId = "az-w1";
                    o.PartitionCount = 4;
                    o.PartitionRebalanceInterval = TimeSpan.FromSeconds(1);
                    o.InboxPollingInterval = TimeSpan.FromMilliseconds(30);
                });

            await using BlobTestHarness worker2 = await BlobTestHarness.StartAsync(
                store2,
                ConfigureTasks,
                o =>
                {
                    o.ConnectionString = AzuriteConnectionString;
                    o.ContainerName = containerName;
                    o.WorkerId = "az-w2";
                    o.PartitionCount = 4;
                    o.PartitionRebalanceInterval = TimeSpan.FromSeconds(1);
                    o.InboxPollingInterval = TimeSpan.FromMilliseconds(30);
                    o.EntityDedupeRetention = TimeSpan.Zero;
                    o.IdleInstanceEvictionTimeout = TimeSpan.FromMilliseconds(50);
                });

            string[] keys = ["a1", "a2", "a3", "a4"];
            foreach (string k in keys)
            {
                await worker2.Client.Entities.SignalEntityAsync(new EntityInstanceId("Account", k), "Add", 500);
            }

            DateTime seedDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < seedDeadline)
            {
                bool allSeeded = true;
                foreach (string k in keys)
                {
                    EntityMetadata<int>? m = await worker2.Client.Entities.GetEntityAsync<int>(new EntityInstanceId("Account", k));
                    if (m is not { IncludesState: true, State: 500 })
                    {
                        allSeeded = false;
                        break;
                    }
                }

                if (allSeeded)
                {
                    break;
                }

                await Task.Delay(50);
            }

            // Act: Run 10 concurrent multi-entity locked transfers across both workers, gracefully stop worker1 mid-run!
            List<string> ids = [];
            for (int i = 0; i < 10; i++)
            {
                string id = await worker2.Client.ScheduleNewOrchestrationInstanceAsync(
                    "AzTransfer",
                    new AzuriteTransfer(keys[i % 4], keys[(i + 1) % 4], 20));
                ids.Add(id);
            }

            await Task.Delay(100);
            await worker1.StopGracefullyAsync();
            await worker1.DisposeAsync();

            OrchestrationMetadata[] results = await Task.WhenAll(
                ids.Select(id => worker2.Client.WaitForInstanceCompletionAsync(id, getInputsAndOutputs: true)))
                .WaitAsync(TimeSpan.FromSeconds(30));

            // Assert: All transfers completed, total balance conserved at 2,000, and range-download/If-Match worked on Azurite!
            Assert.All(results, r => Assert.Equal(OrchestrationRuntimeStatus.Completed, r.RuntimeStatus));

            DateTime unlockDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < unlockDeadline)
            {
                bool anyLocked = false;
                foreach (string k in keys)
                {
                    EntityMetadata? m = await worker2.Client.Entities.GetEntityAsync(new EntityInstanceId("Account", k), includeState: false);
                    if (m?.LockedBy is not null)
                    {
                        anyLocked = true;
                        break;
                    }
                }

                if (!anyLocked)
                {
                    break;
                }

                await Task.Delay(50);
            }

            int total = 0;
            foreach (string k in keys)
            {
                EntityMetadata<int>? m = await worker2.Client.Entities.GetEntityAsync<int>(new EntityInstanceId("Account", k));
                Assert.NotNull(m);
                Assert.Null(m!.LockedBy);
                total += m.State;
            }

            Assert.Equal(2000, total);

            // Also verify query + scheduled signal + delete + CleanEntityStorageAsync against live Azurite.
            EntityInstanceId tempId = new("Account", "temp-delete");
            await worker2.Client.Entities.SignalEntityAsync(
                tempId,
                "Add",
                7,
                new SignalEntityOptions { SignalTime = DateTimeOffset.UtcNow.AddMilliseconds(300) });

            DateTime schedDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < schedDeadline)
            {
                EntityMetadata<int>? m = await worker2.Client.Entities.GetEntityAsync<int>(tempId);
                if (m is { IncludesState: true, State: 7 })
                {
                    break;
                }

                await Task.Delay(50);
            }

            Assert.Equal(7, (await worker2.Client.Entities.GetEntityAsync<int>(tempId))?.State);
            await worker2.Client.Entities.SignalEntityAsync(tempId, "Delete");

            DateTime delDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < delDeadline)
            {
                if (await worker2.Client.Entities.GetEntityAsync(tempId) is null)
                {
                    break;
                }

                await Task.Delay(50);
            }

            await Task.Delay(250);
            CleanEntityStorageResult cleaned = await worker2.Client.Entities.CleanEntityStorageAsync();
            Assert.True(cleaned.EmptyEntitiesRemoved >= 1);
        }
        finally
        {
            await DeleteContainerAsync(containerName);
        }
    }

    sealed record AzuriteTransfer(string From, string To, int Amount);

    sealed class AzuriteAccountEntity : TaskEntity<int>
    {
        public int Add(int delta)
        {
            this.State += delta;
            return this.State;
        }
    }
}
