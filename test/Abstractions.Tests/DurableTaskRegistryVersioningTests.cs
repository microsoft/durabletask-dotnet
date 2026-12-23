// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask.Tests;

public class DurableTaskRegistryVersioningTests
{
    [Fact]
    public void AddOrchestrator_SameLogicalNameDifferentVersions_DoesNotThrow()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddOrchestrator<ShippingWorkflowV1>();
            registry.AddOrchestrator<ShippingWorkflowV2>();
        };

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void AddOrchestrator_SameLogicalNameAndVersion_Throws()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddOrchestrator<DuplicateShippingWorkflowV1>();
            registry.AddOrchestrator<DuplicateShippingWorkflowV1Copy>();
        };

        // Assert
        act.Should().ThrowExactly<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void AddOrchestrator_ExplicitVersionFactory_SameLogicalNameDifferentVersions_DoesNotThrow()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddOrchestrator("ManualWorkflow", new TaskVersion("v1"), () => new ManualWorkflow("v1"));
            registry.AddOrchestrator("ManualWorkflow", new TaskVersion("v2"), () => new ManualWorkflow("v2"));
        };

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void AddActivity_SameLogicalNameDifferentVersions_DoesNotThrow()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddActivity<ShippingActivityV1>();
            registry.AddActivity<ShippingActivityV2>();
        };

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void AddActivity_SameLogicalNameAndVersion_Throws()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddActivity<DuplicateShippingActivityV1>();
            registry.AddActivity<DuplicateShippingActivityV1Copy>();
        };

        // Assert
        act.Should().ThrowExactly<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void AddActivity_ExplicitVersionFactory_SameLogicalNameDifferentVersions_DoesNotThrow()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddActivity("ManualActivity", new TaskVersion("v1"), () => new ManualActivity("v1"));
            registry.AddActivity("ManualActivity", new TaskVersion("v2"), () => new ManualActivity("v2"));
        };

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void AddOrchestratorFunc_ExplicitVersion_SameLogicalNameDifferentVersions_DoesNotThrow()
    {
        // Arrange — exercises the new versioned lambda overload, the function-based equivalent of
        // AddOrchestrator(name, version, factory).
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddOrchestratorFunc<string, string>(
                "LambdaWorkflow",
                new TaskVersion("v1"),
                (ctx, input) => Task.FromResult($"v1:{input}"));
            registry.AddOrchestratorFunc<string, string>(
                "LambdaWorkflow",
                new TaskVersion("v2"),
                (ctx, input) => Task.FromResult($"v2:{input}"));
        };

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void AddOrchestratorFunc_ExplicitVersion_SameLogicalNameAndVersion_Throws()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddOrchestratorFunc<string, string>(
                "LambdaWorkflow",
                new TaskVersion("v1"),
                (ctx, input) => Task.FromResult($"v1:{input}"));
            registry.AddOrchestratorFunc<string, string>(
                "LambdaWorkflow",
                new TaskVersion("v1"),
                (ctx, input) => Task.FromResult($"v1-dup:{input}"));
        };

        // Assert
        act.Should().ThrowExactly<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void AddOrchestratorFunc_UnversionedDefault_RegistersAtUnversionedKey()
    {
        // Arrange — confirm the existing unversioned overload still routes to the unversioned key
        // (i.e., the new versioned overload is purely additive and the unversioned default behaves
        // the same as before).
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddOrchestratorFunc<string, string>(
                "LambdaWorkflow",
                (ctx, input) => Task.FromResult(input));
            // Adding the same name again with no version should collide with the unversioned
            // registration above.
            registry.AddOrchestratorFunc<string, string>(
                "LambdaWorkflow",
                (ctx, input) => Task.FromResult(input));
        };

        // Assert
        act.Should().ThrowExactly<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void AddActivityFunc_ExplicitVersion_SameLogicalNameDifferentVersions_DoesNotThrow()
    {
        // Arrange — exercises the new versioned lambda overload, the function-based equivalent of
        // AddActivity(name, version, factory).
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddActivityFunc<string, string>(
                "LambdaActivity",
                new TaskVersion("v1"),
                (ctx, input) => Task.FromResult($"v1:{input}"));
            registry.AddActivityFunc<string, string>(
                "LambdaActivity",
                new TaskVersion("v2"),
                (ctx, input) => Task.FromResult($"v2:{input}"));
        };

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void AddActivityFunc_ExplicitVersion_SameLogicalNameAndVersion_Throws()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        Action act = () =>
        {
            registry.AddActivityFunc<string, string>(
                "LambdaActivity",
                new TaskVersion("v1"),
                (ctx, input) => Task.FromResult($"v1:{input}"));
            registry.AddActivityFunc<string, string>(
                "LambdaActivity",
                new TaskVersion("v1"),
                (ctx, input) => Task.FromResult($"v1-dup:{input}"));
        };

        // Assert
        act.Should().ThrowExactly<ArgumentException>().WithParameterName("name");
    }

    [Fact]
    public void AddOrchestrator_MultiVersionAttribute_RegistersUnderEachVersion()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        registry.AddOrchestrator<MultiVersionWorkflow>();

        // Assert — a single class declaring "v1,v2" is registered once per declared version.
        registry.OrchestratorsByVersion.Keys.Should().BeEquivalentTo(new[]
        {
            new TaskVersionKey("MultiVersionWorkflow", "v1"),
            new TaskVersionKey("MultiVersionWorkflow", "v2"),
        });
    }

    [Fact]
    public void AddActivity_MultiVersionAttribute_RegistersUnderEachVersion()
    {
        // Arrange
        DurableTaskRegistry registry = new();

        // Act
        registry.AddActivity<MultiVersionActivity>();

        // Assert
        registry.ActivitiesByVersion.Keys.Should().BeEquivalentTo(new[]
        {
            new TaskVersionKey("MultiVersionActivity", "v1"),
            new TaskVersionKey("MultiVersionActivity", "v2"),
        });
    }

    [Fact]
    public void MultiVersionRegistration_CollisionLeavesRegistryUnchanged()
    {
        // Arrange
        DurableTaskRegistry registry = new();
        registry.AddOrchestrator("MultiVersionWorkflow", new TaskVersion("v2"), () => Mock.Of<ITaskOrchestrator>());
        registry.AddActivity("MultiVersionActivity", new TaskVersion("v2"), () => Mock.Of<ITaskActivity>());

        // Act
        Action addOrchestrator = () => registry.AddOrchestrator<MultiVersionWorkflow>();
        Action addActivity = () => registry.AddActivity<MultiVersionActivity>();

        // Assert
        addOrchestrator.Should().ThrowExactly<ArgumentException>().WithParameterName("name");
        addActivity.Should().ThrowExactly<ArgumentException>().WithParameterName("name");
        registry.OrchestratorsByVersion.Keys.Should().ContainSingle().Which.Version.Should().Be("v2");
        registry.ActivitiesByVersion.Keys.Should().ContainSingle().Which.Version.Should().Be("v2");
    }

    [DurableTask("ShippingWorkflow", Version = "v1")]
    sealed class ShippingWorkflowV1 : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
            => Task.FromResult("v1");
    }

    [DurableTask("ShippingWorkflow", Version = "v2")]
    sealed class ShippingWorkflowV2 : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
            => Task.FromResult("v2");
    }

    [DurableTask("DuplicateWorkflow", Version = "v1")]
    sealed class DuplicateShippingWorkflowV1 : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
            => Task.FromResult("v1");
    }

    [DurableTask("DuplicateWorkflow", Version = "v1")]
    sealed class DuplicateShippingWorkflowV1Copy : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
            => Task.FromResult("v1-copy");
    }

    [DurableTask("ShippingActivity", Version = "v1")]
    sealed class ShippingActivityV1 : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
            => Task.FromResult("v1");
    }

    [DurableTask("ShippingActivity", Version = "v2")]
    sealed class ShippingActivityV2 : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
            => Task.FromResult("v2");
    }

    [DurableTask("DuplicateActivity", Version = "v1")]
    sealed class DuplicateShippingActivityV1 : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
            => Task.FromResult("v1");
    }

    [DurableTask("DuplicateActivity", Version = "v1")]
    sealed class DuplicateShippingActivityV1Copy : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
            => Task.FromResult("v1-copy");
    }

    sealed class ManualWorkflow : TaskOrchestrator<string, string>
    {
        readonly string marker;

        public ManualWorkflow(string marker)
        {
            this.marker = marker;
        }

        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
            => Task.FromResult(this.marker);
    }

    sealed class ManualActivity : TaskActivity<string, string>
    {
        readonly string marker;

        public ManualActivity(string marker)
        {
            this.marker = marker;
        }

        public override Task<string> RunAsync(TaskActivityContext context, string input)
            => Task.FromResult(this.marker);
    }

    [DurableTask("MultiVersionWorkflow", Versions = "v1,v2")]
    sealed class MultiVersionWorkflow : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
            => Task.FromResult(input);
    }

    [DurableTask("MultiVersionActivity", Versions = "v1,v2")]
    sealed class MultiVersionActivity : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
            => Task.FromResult(input);
    }
}
