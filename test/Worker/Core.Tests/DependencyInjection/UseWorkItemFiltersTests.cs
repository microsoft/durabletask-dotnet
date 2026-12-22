// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.DurableTask.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.DurableTask.Worker.Tests;

public class UseWorkItemFiltersTests
{
    [Fact]
    public void UseWorkItemFilters_NullBuilder_Throws()
    {
        // Arrange
        IDurableTaskWorkerBuilder builder = null!;

        // Act
        Action act = () => builder.UseWorkItemFilters(null);

        // Assert
        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("builder");
    }

    [Fact]
    public void UseWorkItemFilters_WithExplicitFilters_RegistersFilters()
    {
        // Arrange
        ServiceCollection services = new();
        DefaultDurableTaskWorkerBuilder builder = new("test", services);
        builder.AddTasks(registry =>
        {
            registry.AddOrchestrator<TestOrchestrator>();
            registry.AddActivity<TestActivity>();
            registry.AddEntity<TestEntity>();
        });
        DurableTaskWorkerWorkItemFilters filters = new()
        {
            Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = nameof(TestOrchestrator), Versions = ["1.0"] }],
            Activities = [new DurableTaskWorkerWorkItemFilters.ActivityFilter { Name = nameof(TestActivity), Versions = [] }],
            Entities = [new DurableTaskWorkerWorkItemFilters.EntityFilter { Name = nameof(TestEntity) }],
        };

        // Act
        builder.UseWorkItemFilters(filters);
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().BeEquivalentTo(filters.Orchestrations);
        actual.Activities.Should().BeEquivalentTo(filters.Activities);
        actual.Entities.Should().BeEquivalentTo(filters.Entities);
    }

    [Fact]
    public void UseWorkItemFilters_ReturnsBuilder_ForChaining()
    {
        // Arrange
        ServiceCollection services = new();
        DefaultDurableTaskWorkerBuilder builder = new("test", services);

        // Act
        IDurableTaskWorkerBuilder result = builder.UseWorkItemFilters(null);

        // Assert
        result.Should().BeSameAs(builder);
    }

    [Fact]
    public void WorkItemFilters_DefaultFromRegistry_WhenExplicitlyOptedIn()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle(o => o.Name == nameof(TestOrchestrator));
        actual.Activities.Should().ContainSingle(a => a.Name == nameof(TestActivity));
    }

    [Fact]
    public void WorkItemFilters_DefaultWithEntity_WhenExplicitlyOptedIn()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddEntity<TestEntity>();
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Entities.Should().ContainSingle(e => e.Name == nameof(TestEntity));
    }

    [Fact]
    public void WorkItemFilters_DefaultNullWithVersioningCurrentOrOlder_WhenExplicitlyOptedIn()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = "1.0",
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert — unversioned-only registry produces an empty version list (filter wildcard) so the
        // backend can deliver versioned work items that the factory resolves via the documented
        // unversioned-fallback in DurableTaskFactory.TryCreateOrchestrator. Mixed and versioned-only
        // names emit concrete version sets instead.
        actual.Orchestrations.Should().ContainSingle(o => o.Name == nameof(TestOrchestrator) && o.Versions.Count == 0);
        actual.Activities.Should().ContainSingle(a => a.Name == nameof(TestActivity) && a.Versions.Count == 0);
    }

    [Fact]
    public void WorkItemFilters_CurrentOrOlder_FiltersOutNewerThanWorkerVersion()
    {
        // Arrange — register v1 and v2 of the same logical name. With CurrentOrOlder at worker version
        // "v1", the backend should only be asked for versions <= v1 so it never streams v2 work items
        // the worker would reject after the fact.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<VersionedFilterWorkflowV1>();
                registry.AddOrchestrator<VersionedFilterWorkflowV2>();
                registry.AddActivity<VersionedFilterActivityV1>();
                registry.AddActivity<VersionedFilterActivityV2>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = "v1",
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert — v2 is dropped because it is newer than the worker version.
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be("FilterWorkflow");
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo(["v1"]);
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be("FilterActivity");
        actual.Activities[0].Versions.Should().BeEquivalentTo(["v1"]);
    }

    [Fact]
    public void WorkItemFilters_CurrentOrOlder_KeepsVersionsEqualToOrOlderThanWorkerVersion()
    {
        // Arrange — register v1 and v2 with CurrentOrOlder at worker version "v2". Both are <= v2, so
        // both should survive the filter.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<VersionedFilterWorkflowV1>();
                registry.AddOrchestrator<VersionedFilterWorkflowV2>();
                registry.AddActivity<VersionedFilterActivityV1>();
                registry.AddActivity<VersionedFilterActivityV2>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = "v2",
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be("FilterWorkflow");
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo(["v1", "v2"]);
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be("FilterActivity");
        actual.Activities[0].Versions.Should().BeEquivalentTo(["v1", "v2"]);
    }

    [Fact]
    public void WorkItemFilters_CurrentOrOlder_RetainsUnversionedAlongsideOlderVersions()
    {
        // Arrange — register an unversioned, v1, and v2 registration under the same logical name with
        // CurrentOrOlder at worker version "v1". The unversioned ("") entry is always older than any
        // defined worker version, so it stays as a fallback; v2 is dropped as newer.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<UnversionedFilterWorkflow>();
                registry.AddOrchestrator<VersionedFilterWorkflowV1>();
                registry.AddOrchestrator<VersionedFilterWorkflowV2>();
                registry.AddActivity<UnversionedFilterActivity>();
                registry.AddActivity<VersionedFilterActivityV1>();
                registry.AddActivity<VersionedFilterActivityV2>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = "v1",
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert — "" (unversioned) and v1 are retained, v2 is filtered out.
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be("FilterWorkflow");
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo([string.Empty, "v1"]);
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be("FilterActivity");
        actual.Activities[0].Versions.Should().BeEquivalentTo([string.Empty, "v1"]);
    }

    [Fact]
    public void WorkItemFilters_CurrentOrOlder_DoesNotWildcardNamesWithOnlyNewerVersions()
    {
        // Arrange
        DurableTaskRegistry registry = new();
        registry.AddOrchestrator<UnversionedFilterWorkflow>();
        registry.AddOrchestrator<VersionedFilterWorkflowV2>();
        registry.AddActivity<VersionedFilterActivityV2>();
        DurableTaskWorkerOptions options = new()
        {
            Versioning = new()
            {
                Version = "v1",
                MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
            },
        };

        // Act
        DurableTaskWorkerWorkItemFilters filters = DurableTaskWorkerWorkItemFilters.FromDurableTaskRegistry(registry, options);

        // Assert
        filters.Orchestrations.Should().ContainSingle().Which.Versions.Should().Equal(string.Empty);
        filters.Activities.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "FilterActivity")]
    public void WorkItemFilters_CurrentOrOlder_LaterOverrideWins(bool useExplicitFilters, string? activityName)
    {
        // Arrange
        ServiceCollection services = new();
        DurableTaskWorkerWorkItemFilters? replacement = useExplicitFilters ? new() : null;
        if (activityName is not null)
        {
            replacement!.Activities = [new(activityName, ["v2"])];
        }

        services.AddDurableTaskWorker("overridden", builder =>
        {
            RegisterWorkerWithOnlyNewerTasks(builder);
            builder.UseWorkItemFilters();
            builder.UseWorkItemFilters(replacement);
        });
        services.AddDurableTaskWorker("generated", builder =>
        {
            RegisterWorkerWithOnlyNewerTasks(builder);
            builder.UseWorkItemFilters(null);
            builder.UseWorkItemFilters();
            builder.UseWorkItemFilters();
        });

        // Act
        using ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> monitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters filters = monitor.Get("overridden");
        Action getGenerated = () => monitor.Get("generated");

        // Assert
        filters.Orchestrations.Should().BeEmpty();
        filters.Entities.Should().BeEmpty();
        if (activityName is null)
        {
            filters.Activities.Should().BeEmpty();
        }
        else
        {
            filters.Activities.Should().ContainSingle().Which.Name.Should().Be(activityName);
            filters.Activities[0].Versions.Should().Equal("v2");
        }

        getGenerated.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().ContainSingle().Which.Should().Contain("CurrentOrOlder worker version 'v1'");

        static void RegisterWorkerWithOnlyNewerTasks(IDurableTaskWorkerBuilder builder)
        {
            builder.AddTasks(registry => registry.AddActivity<VersionedFilterActivityV2>());
            builder.UseVersioning(new()
            {
                Version = "v1",
                MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
            });
        }
    }

    [Fact]
    public void WorkItemFilters_DefaultNullWithVersioningNone_WhenExplicitlyOptedIn()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = "1.0",
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.None,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert — unversioned-only registry emits the filter wildcard regardless of MatchStrategy
        // (so long as it's not Strict), so the backend can deliver versioned work items that the
        // factory resolves via the documented unversioned-fallback path.
        actual.Orchestrations.Should().ContainSingle(o => o.Name == nameof(TestOrchestrator) && o.Versions.Count == 0);
        actual.Activities.Should().ContainSingle(a => a.Name == nameof(TestActivity) && a.Versions.Count == 0);
    }

    [Fact]
    public void WorkItemFilters_DefaultVersionWithVersioningStrict_NarrowsGeneratedFilters_WhenExplicitlyOptedIn()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = "1.0",
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.Strict,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be(nameof(TestOrchestrator));
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo(["1.0"]);
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be(nameof(TestActivity));
        actual.Activities[0].Versions.Should().BeEquivalentTo(["1.0"]);
    }

    [Fact]
    public void WorkItemFilters_MixedRegistrationsWithVersioningStrict_UseConfiguredWorkerVersion()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<UnversionedFilterWorkflow>();
                registry.AddOrchestrator<VersionedFilterWorkflowV2>();
                registry.AddActivity<UnversionedFilterActivity>();
                registry.AddActivity<VersionedFilterActivityV2>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = "1.0",
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.Strict,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be("FilterWorkflow");
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo(["1.0"]);
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be("FilterActivity");
        actual.Activities[0].Versions.Should().BeEquivalentTo(["1.0"]);
    }

    [Fact]
    public void WorkItemFilters_StrictWithEmptyWorkerVersion_NarrowsFilterToUnversioned()
    {
        // Arrange — Strict + Version="" means the worker only accepts unversioned work items. The filter
        // must narrow each name to [""] rather than emitting no version constraint (which would match all
        // versions and leave the worker to reject mismatches after the fact).
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<UnversionedFilterWorkflow>();
                registry.AddActivity<UnversionedFilterActivity>();
            });
            builder.Configure(options =>
            {
                options.Versioning = new DurableTaskWorkerOptions.VersioningOptions
                {
                    Version = string.Empty,
                    MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.Strict,
                };
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be("FilterWorkflow");
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo([string.Empty]);
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be("FilterActivity");
        actual.Activities[0].Versions.Should().BeEquivalentTo([string.Empty]);
    }

    [Fact]
    public void WorkItemFilters_VersionedOrchestrators_GroupVersionsByLogicalName()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<VersionedFilterWorkflowV1>();
                registry.AddOrchestrator<VersionedFilterWorkflowV2>();
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be("FilterWorkflow");
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo(["v1", "v2"]);
    }

    [Fact]
    public void WorkItemFilters_UnversionedAndVersionedOrchestrators_EmitConcreteVersionList()
    {
        // Arrange — register both an unversioned and a v2 orchestration under the same logical name.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<UnversionedFilterWorkflow>();
                registry.AddOrchestrator<VersionedFilterWorkflowV2>();
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert — emit ["", "v2"] (the literal registered set) instead of [] (match all). The factory's
        // dispatch rule refuses unversioned-fallback once any versioned registration exists, so emitting
        // [] here would cause the backend to stream unregistered versions the worker would then reject.
        actual.Orchestrations.Should().ContainSingle();
        actual.Orchestrations[0].Name.Should().Be("FilterWorkflow");
        actual.Orchestrations[0].Versions.Should().BeEquivalentTo([string.Empty, "v2"]);
    }

    [Fact]
    public void WorkItemFilters_VersionedActivities_GroupVersionsByLogicalName()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddActivity<VersionedFilterActivityV1>();
                registry.AddActivity<VersionedFilterActivityV2>();
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be("FilterActivity");
        actual.Activities[0].Versions.Should().BeEquivalentTo(["v1", "v2"]);
    }

    [Fact]
    public void WorkItemFilters_UnversionedAndVersionedActivities_EmitConcreteVersionList()
    {
        // Arrange — register both an unversioned and a v2 activity under the same logical name.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddActivity<UnversionedFilterActivity>();
                registry.AddActivity<VersionedFilterActivityV2>();
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert — emit ["", "v2"] (the literal registered set) instead of [] (match all). Same rationale
        // as the orchestrator-side test: dispatch refuses unversioned-fallback once any versioned
        // registration exists.
        actual.Activities.Should().ContainSingle();
        actual.Activities[0].Name.Should().Be("FilterActivity");
        actual.Activities[0].Versions.Should().BeEquivalentTo([string.Empty, "v2"]);
    }

    [Fact]
    public void WorkItemFilters_CurrentOrOlder_EmptyRegistry_ProducesEmptyFilters()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(_ => { });
            builder.UseVersioning(new()
            {
                Version = "v1",
                MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().BeEmpty();
        actual.Activities.Should().BeEmpty();
        actual.Entities.Should().BeEmpty();
    }

    [Fact]
    public void WorkItemFilters_DefaultNoFilters_WhenNoExplicitOptIn()
    {
        // Arrange - register tasks but do NOT call UseWorkItemFilters()
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
                registry.AddEntity<TestEntity>();
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert - with no explicit opt-in, filters should be empty (legacy behavior)
        actual.Orchestrations.Should().BeEmpty();
        actual.Activities.Should().BeEmpty();
        actual.Entities.Should().BeEmpty();
    }

    [Fact]
    public void WorkItemFilters_ExplicitFiltersOverrideAutoGenerated()
    {
        // Arrange - the explicit filter names must reference registered tasks, but the explicit
        // filters should still fully replace auto-generated ones (e.g., zero out Activities even
        // though TestActivity is registered).
        ServiceCollection services = new();
        DurableTaskWorkerWorkItemFilters customFilters = new()
        {
            Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = nameof(TestOrchestrator), Versions = ["2.0"] }],
            Activities = [],
            Entities = [],
        };

        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.UseWorkItemFilters(customFilters);
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle(o => o.Name == nameof(TestOrchestrator) && o.Versions.Contains("2.0"));
        actual.Activities.Should().BeEmpty();
        actual.Entities.Should().BeEmpty();
    }

    [Fact]
    public void WorkItemFilters_NullClearsAutoGeneratedFilters()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.UseWorkItemFilters();  // opt-in to auto-generated filters
            builder.UseWorkItemFilters(null); // then clear them
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().BeEmpty();
        actual.Activities.Should().BeEmpty();
        actual.Entities.Should().BeEmpty();
    }

    [Fact]
    public void WorkItemFilters_EmptyFiltersClearAutoGenerated()
    {
        // Arrange
        ServiceCollection services = new();
        DurableTaskWorkerWorkItemFilters emptyFilters = new()
        {
            Orchestrations = [],
            Activities = [],
            Entities = [],
        };

        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.UseWorkItemFilters(); // opt-in to auto-generated filters
            builder.UseWorkItemFilters(emptyFilters); // then clear them with empty
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().BeEmpty();
        actual.Activities.Should().BeEmpty();
        actual.Entities.Should().BeEmpty();
    }

    [Fact]
    public void WorkItemFilters_NamedBuilders_HaveUniqueDefaultFilters_WhenExplicitlyOptedIn()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("worker1", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters();
        });
        services.AddDurableTaskWorker("worker2", builder =>
        {
            builder.AddTasks(registry => registry.AddActivity<TestActivity>());
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();

        DurableTaskWorkerWorkItemFilters worker1Filters = filtersMonitor.Get("worker1");
        DurableTaskWorkerWorkItemFilters worker2Filters = filtersMonitor.Get("worker2");

        // Assert
        worker1Filters.Orchestrations.Should().ContainSingle(o => o.Name == nameof(TestOrchestrator));
        worker1Filters.Activities.Should().BeEmpty();

        worker2Filters.Activities.Should().ContainSingle(a => a.Name == nameof(TestActivity));
        worker2Filters.Orchestrations.Should().BeEmpty();

        worker1Filters.Should().NotBeSameAs(worker2Filters);
    }

    [Fact]
    public void WorkItemFilters_ExplicitOrchestrationFilterNotRegistered_ThrowsOnGet()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "NotRegistered" }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().Contain(f => f.Contains("Orchestrations: [NotRegistered]"));
    }

    [Fact]
    public void WorkItemFilters_ExplicitActivityFilterNotRegistered_ThrowsOnGet()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddActivity<TestActivity>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Activities = [new DurableTaskWorkerWorkItemFilters.ActivityFilter { Name = "Ghost" }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().Contain(f => f.Contains("Activities: [Ghost]"));
    }

    [Fact]
    public void WorkItemFilters_ExplicitEntityFilterNotRegistered_ThrowsOnGet()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddEntity<TestEntity>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Entities = [new DurableTaskWorkerWorkItemFilters.EntityFilter { Name = "missing" }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().Contain(f => f.Contains("Entities: [missing]"));
    }

    [Fact]
    public void WorkItemFilters_MultipleUnknownNames_AreAllReported()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
            });
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations =
                [
                    new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = nameof(TestOrchestrator) },
                    new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "MissingOrch" },
                ],
                Activities =
                [
                    new DurableTaskWorkerWorkItemFilters.ActivityFilter { Name = "MissingActivity" },
                ],
                Entities =
                [
                    new DurableTaskWorkerWorkItemFilters.EntityFilter { Name = "missingEntity" },
                ],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().ContainSingle()
            .Which.Should().Match(f =>
                ((string)f).Contains("Orchestrations: [MissingOrch]")
                && ((string)f).Contains("Activities: [MissingActivity]")
                && ((string)f).Contains("Entities: [missingEntity]"));
    }

    [Fact]
    public void WorkItemFilters_AllExplicitFiltersRegistered_DoesNotThrow()
    {
        // Arrange
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry =>
            {
                registry.AddOrchestrator<TestOrchestrator>();
                registry.AddActivity<TestActivity>();
                registry.AddEntity<TestEntity>();
            });
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = nameof(TestOrchestrator) }],
                Activities = [new DurableTaskWorkerWorkItemFilters.ActivityFilter { Name = nameof(TestActivity) }],
                Entities = [new DurableTaskWorkerWorkItemFilters.EntityFilter { Name = nameof(TestEntity) }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void WorkItemFilters_FilterNameDiffersInCase_DoesNotThrow()
    {
        // Arrange - TaskName equality is OrdinalIgnoreCase, so casing should not matter.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter
                {
                    Name = nameof(TestOrchestrator).ToUpperInvariant(),
                }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void WorkItemFilters_InvalidExplicitOverwrittenByAutoGen_DoesNotThrow()
    {
        // Arrange - the second UseWorkItemFilters() overwrites the invalid explicit filters with
        // auto-generated ones. The validator must run against the final state (auto-gen), not the
        // intermediate (invalid) state.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "WillBeOverwritten" }],
            });
            builder.UseWorkItemFilters();
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = filtersMonitor.Get("test");

        // Assert
        actual.Orchestrations.Should().ContainSingle(o => o.Name == nameof(TestOrchestrator));
    }

    [Fact]
    public void WorkItemFilters_InvalidExplicitOverwrittenByNull_DoesNotThrow()
    {
        // Arrange - clearing filters with null must not throw based on the cleared, prior-invalid state.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "Bogus" }],
            });
            builder.UseWorkItemFilters(null);
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        DurableTaskWorkerWorkItemFilters actual = null!;
        Action act = () => actual = filtersMonitor.Get("test");

        // Assert
        act.Should().NotThrow();
        actual.Orchestrations.Should().BeEmpty();
        actual.Activities.Should().BeEmpty();
        actual.Entities.Should().BeEmpty();
    }

    [Fact]
    public void WorkItemFilters_InvalidExplicitOverwrittenByValidExplicit_DoesNotThrow()
    {
        // Arrange - the last UseWorkItemFilters call wins; validation must reflect the final state.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "Stale" }],
            });
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = nameof(TestOrchestrator) }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void WorkItemFilters_NullExplicitFilters_DoNotRegisterValidator()
    {
        // Arrange - passing null is an explicit opt-out; no validator should be registered because
        // there is nothing to validate (and the worker should not pull DurableTaskRegistry into the
        // resolution chain when filtering is disabled).
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(_ => { });
            builder.UseWorkItemFilters(null);
        });

        // Assert - no validator registered.
        services.Should().NotContain(
            d => d.ServiceType == typeof(IValidateOptions<DurableTaskWorkerWorkItemFilters>),
            "passing null should not opt the worker into filter-name validation");
    }

    [Fact]
    public void WorkItemFilters_EmptyExplicitFilters_DoNotRegisterValidator()
    {
        // Arrange - an explicit but empty filter set has nothing to validate, so the validator
        // should not be registered.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(_ => { });
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters());
        });

        // Assert
        services.Should().NotContain(
            d => d.ServiceType == typeof(IValidateOptions<DurableTaskWorkerWorkItemFilters>),
            "empty filters have nothing to validate");
    }

    [Fact]
    public void WorkItemFilters_DefaultNamedWorkerInvalidFilter_FailureMessageUsesDefaultPlaceholder()
    {
        // Arrange - default-name worker (Options.DefaultName == string.Empty) with an invalid filter.
        // The failure message should display "<default>" instead of an empty quoted name so the
        // misconfigured worker is identifiable.
        ServiceCollection services = new();
        services.AddDurableTaskWorker(builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "DoesNotExist" }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get(Options.DefaultName);

        // Assert
        act.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().ContainSingle()
            .Which.Should().Contain("worker '<default>'");
    }

    [Fact]
    public void WorkItemFilters_RepeatedExplicitInvalidCalls_ReportFailureExactlyOnce()
    {
        // Arrange - even when the final state is invalid, the failure should be reported by a single
        // validator, not duplicated once per UseWorkItemFilters call.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("test", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "Bogus1" }],
            });
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "Bogus2" }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();
        Action act = () => filtersMonitor.Get("test");

        // Assert - one Failures entry, not two; the final state ("Bogus2") is what fails.
        act.Should().Throw<OptionsValidationException>()
            .Which.Failures.Should().ContainSingle()
            .Which.Should().Contain("Orchestrations: [Bogus2]");
    }

    [Fact]
    public void WorkItemFilters_ValidationIsScopedToEachNamedWorker()
    {
        // Arrange - worker A has invalid explicit filters; worker B is fine.
        // Getting B's options should not throw because of A's misconfiguration.
        ServiceCollection services = new();
        services.AddDurableTaskWorker("workerA", builder =>
        {
            builder.AddTasks(registry => registry.AddOrchestrator<TestOrchestrator>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Orchestrations = [new DurableTaskWorkerWorkItemFilters.OrchestrationFilter { Name = "Unknown" }],
            });
        });
        services.AddDurableTaskWorker("workerB", builder =>
        {
            builder.AddTasks(registry => registry.AddActivity<TestActivity>());
            builder.UseWorkItemFilters(new DurableTaskWorkerWorkItemFilters
            {
                Activities = [new DurableTaskWorkerWorkItemFilters.ActivityFilter { Name = nameof(TestActivity) }],
            });
        });

        // Act
        ServiceProvider provider = services.BuildServiceProvider();
        IOptionsMonitor<DurableTaskWorkerWorkItemFilters> filtersMonitor =
            provider.GetRequiredService<IOptionsMonitor<DurableTaskWorkerWorkItemFilters>>();

        Action getA = () => filtersMonitor.Get("workerA");
        Action getB = () => filtersMonitor.Get("workerB");

        // Assert
        getA.Should().Throw<OptionsValidationException>();
        getB.Should().NotThrow();
    }

    sealed class TestOrchestrator : TaskOrchestrator<object, object>
    {
        public override Task<object> RunAsync(TaskOrchestrationContext context, object input)
        {
            throw new NotImplementedException();
        }
    }

    [DurableTask("FilterWorkflow", Version = "v1")]
    sealed class VersionedFilterWorkflowV1 : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
        {
            return Task.FromResult("v1");
        }
    }

    [DurableTask("FilterWorkflow", Version = "v2")]
    sealed class VersionedFilterWorkflowV2 : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
        {
            return Task.FromResult("v2");
        }
    }

    [DurableTask("FilterWorkflow")]
    sealed class UnversionedFilterWorkflow : TaskOrchestrator<string, string>
    {
        public override Task<string> RunAsync(TaskOrchestrationContext context, string input)
        {
            return Task.FromResult("unversioned");
        }
    }

    sealed class TestActivity : TaskActivity<object, object>
    {
        public override Task<object> RunAsync(TaskActivityContext context, object input)
        {
            throw new NotImplementedException();
        }
    }

    [DurableTask("FilterActivity", Version = "v1")]
    sealed class VersionedFilterActivityV1 : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
        {
            return Task.FromResult("v1");
        }
    }

    [DurableTask("FilterActivity", Version = "v2")]
    sealed class VersionedFilterActivityV2 : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
        {
            return Task.FromResult("v2");
        }
    }

    [DurableTask("FilterActivity")]
    sealed class UnversionedFilterActivity : TaskActivity<string, string>
    {
        public override Task<string> RunAsync(TaskActivityContext context, string input)
        {
            return Task.FromResult("unversioned");
        }
    }

    sealed class TestEntity : TaskEntity<object>
    {
    }
}
