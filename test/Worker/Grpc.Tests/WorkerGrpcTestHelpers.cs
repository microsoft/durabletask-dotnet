// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace Microsoft.DurableTask.Worker.Grpc.Tests;

sealed class OptionsMonitorStub<T> : IOptionsMonitor<T>
{
    readonly T value;

    public OptionsMonitorStub(T value)
    {
        this.value = value;
    }

    public T CurrentValue => this.value;

    public T Get(string? name) => this.value;

    public IDisposable OnChange(Action<T, string?> listener) => NullDisposable.Instance;

    sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}

sealed class NullOutput : ITestOutputHelper
{
    public void WriteLine(string message)
    {
    }

    public void WriteLine(string format, params object[] args)
    {
    }
}

sealed class SimpleLoggerFactory : ILoggerFactory
{
    readonly ILoggerProvider provider;

    public SimpleLoggerFactory(ILoggerProvider provider)
    {
        this.provider = provider;
    }

    public void AddProvider(ILoggerProvider loggerProvider)
    {
    }

    public ILogger CreateLogger(string categoryName) => this.provider.CreateLogger(categoryName);

    public void Dispose()
    {
    }
}
