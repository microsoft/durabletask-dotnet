// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.DurableTask.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Microsoft.DurableTask.Grpc.Tests;

public sealed class GrpcSidecarFixture : IDisposable
{
    const string ListenHost = "localhost";

    readonly IHost host;
    readonly InMemoryDurableTaskBackend backend;

    public GrpcSidecarFixture()
        : this(new InMemoryDurableTaskBackend())
    {
    }

    internal GrpcSidecarFixture(InMemoryDurableTaskBackend backend)
    {
        this.backend = backend;
        string address = $"http://{ListenHost}:{Random.Shared.Next(30000, 40000)}";
        this.host = Host.CreateDefaultBuilder()
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder
                    .UseKestrel(options =>
                    {
                        options.ConfigureEndpointDefaults(listenOptions => listenOptions.Protocols = HttpProtocols.Http2);
                    })
                    .UseUrls(address)
                    .ConfigureServices(services =>
                    {
                        services.AddGrpc();
                        services.AddSingleton(backend);
                        services.AddSingleton<NativeTaskHubGrpcServer>();
                    })
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints =>
                        {
                            endpoints.MapGrpcService<NativeTaskHubGrpcServer>();
                        });
                    });
            })
            .Build();

        this.host.Start();
        this.Channel = GrpcChannel.ForAddress(address);
    }

    public GrpcChannel Channel { get; }

    public void Dispose()
    {
        this.Channel.ShutdownAsync().GetAwaiter().GetResult();
        this.backend.DisposeAsync().AsTask().GetAwaiter().GetResult();
        this.host.StopAsync().GetAwaiter().GetResult();
        this.host.Dispose();
    }
}
