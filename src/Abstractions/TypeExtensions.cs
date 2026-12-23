// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.DurableTask;

/// <summary>
/// Extensions for <see cref="Type" />.
/// </summary>
static class TypeExtensions
{
    /// <summary>
    /// Gets the task name for a type.
    /// </summary>
    /// <param name="type">The type to get a task name for.</param>
    /// <returns>The task name.</returns>
    public static TaskName GetTaskName(this Type type)
    {
        // IMPORTANT: This logic needs to be kept consistent with the source generator logic.
        Check.NotNull(type);
        return Attribute.GetCustomAttribute(type, typeof(DurableTaskAttribute)) switch
        {
            DurableTaskAttribute { Name.Name: not null and not "" } attr => attr.Name,
            _ => new TaskName(type.Name),
        };
    }

    /// <summary>
    /// Gets the durable task version for a type.
    /// </summary>
    /// <param name="type">The type to get the durable task version for.</param>
    /// <returns>The durable task version.</returns>
    /// <remarks>
    /// When <see cref="DurableTaskAttribute.Versions"/> declares multiple versions, this
    /// returns only the first declared version. Prefer <see cref="GetDurableTaskVersions"/> when all declared
    /// versions are needed (for example, when registering a type under every version it supports).
    /// </remarks>
    internal static TaskVersion GetDurableTaskVersion(this Type type)
    {
        // IMPORTANT: This logic needs to be kept consistent with the source generator logic.
        Check.NotNull(type);
        IReadOnlyList<TaskVersion> versions = type.GetDurableTaskVersions();
        return versions[0];
    }

    /// <summary>
    /// Gets every durable task version declared for a type.
    /// </summary>
    /// <param name="type">The type to get the durable task versions for.</param>
    /// <returns>
    /// The distinct (case-insensitive) set of declared versions in declaration order.
    /// An unversioned type yields a single <see cref="TaskVersion.Unversioned"/> entry.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when a version is whitespace-only or both version properties are non-empty.
    /// </exception>
    internal static IReadOnlyList<TaskVersion> GetDurableTaskVersions(this Type type)
    {
        // IMPORTANT: This logic needs to be kept consistent with the source generator logic.
        Check.NotNull(type);
        DurableTaskAttribute? attr = (DurableTaskAttribute?)Attribute.GetCustomAttribute(type, typeof(DurableTaskAttribute));
        if (string.IsNullOrEmpty(attr?.Versions))
        {
            return new[] { new TaskVersion(attr?.Version) };
        }

        if (!string.IsNullOrEmpty(attr!.Version))
        {
            throw new ArgumentException("Specify either Version or Versions on [DurableTask], not both.", nameof(type));
        }

        List<TaskVersion> versions = new();
        foreach (string segment in attr.Versions!.Split(','))
        {
            if (segment.Length == 0)
            {
                // Truly-empty entry (e.g. a trailing or doubled comma). Skip silently.
                continue;
            }

            string trimmed = segment.Trim();
            if (trimmed.Length == 0)
            {
                // Whitespace-only entry. Fail closed, consistent with the TaskVersion constructor and the
                // source generator's DURABLE3005 diagnostic.
                throw new ArgumentException(
                    "A [DurableTask] Version entry must not be whitespace-only. Provide non-empty version " +
                    "values or omit Versions to declare an unversioned task.",
                    nameof(type));
            }

            TaskVersion version = new(trimmed);
            if (!versions.Contains(version))
            {
                versions.Add(version);
            }
        }

        return versions.Count > 0 ? versions : new[] { TaskVersion.Unversioned };
    }
}
