// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using Microsoft.DurableTask.Entities;

namespace Microsoft.DurableTask.Worker;

/// <summary>
/// A factory for creating orchestrators, activities, and entities.
/// </summary>
public interface IDurableTaskFactory
{
    /// <summary>
    /// Tries to create an activity given a name.
    /// </summary>
    /// <param name="name">The name of the activity.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="activity">The activity or <c>null</c> if it does not exist.</param>
    /// <returns>True if activity was created, false otherwise.</returns>
    bool TryCreateActivity(
        TaskName name, IServiceProvider serviceProvider, [NotNullWhen(true)] out ITaskActivity? activity);

    /// <summary>
    /// Tries to create an activity given a name and version.
    /// </summary>
    /// <param name="name">The name of the activity.</param>
    /// <param name="version">The version of the activity.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="activity">The activity or <c>null</c> if it does not exist.</param>
    /// <returns>True if activity was created, false otherwise.</returns>
    bool TryCreateActivity(
        TaskName name, TaskVersion version, IServiceProvider serviceProvider, [NotNullWhen(true)] out ITaskActivity? activity)
        => this.TryCreateActivity(name, serviceProvider, out activity);

    /// <summary>
    /// Tries to create an orchestrator given a name.
    /// </summary>
    /// <param name="name">The name of the orchestrator.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="orchestrator">The orchestrator or <c>null</c> if it does not exist.</param>
    /// <returns>True if orchestrator was created, false otherwise.</returns>
    bool TryCreateOrchestrator(
        TaskName name, IServiceProvider serviceProvider, [NotNullWhen(true)] out ITaskOrchestrator? orchestrator);

    /// <summary>
    /// Tries to create an orchestrator given a name and version.
    /// </summary>
    /// <param name="name">The name of the orchestrator.</param>
    /// <param name="version">The version of the orchestrator.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="orchestrator">The orchestrator or <c>null</c> if it does not exist.</param>
    /// <returns>True if orchestrator was created, false otherwise.</returns>
    bool TryCreateOrchestrator(
        TaskName name, TaskVersion version, IServiceProvider serviceProvider, [NotNullWhen(true)] out ITaskOrchestrator? orchestrator)
        => this.TryCreateOrchestrator(name, serviceProvider, out orchestrator);

    /// <summary>
    /// Tries to create an entity given a name.
    /// </summary>
    /// <param name="name">The name of the entity.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="entity">The entity or <c>null</c> if it does not exist.</param>
    /// <returns>True if entity was created, false otherwise.</returns>
    bool TryCreateEntity(
        TaskName name, IServiceProvider serviceProvider, [NotNullWhen(true)] out ITaskEntity? entity);
}
