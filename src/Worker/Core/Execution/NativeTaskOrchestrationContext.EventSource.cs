// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Event source and buffering helpers for <see cref="NativeTaskOrchestrationContext"/>.
/// </summary>
sealed partial class NativeTaskOrchestrationContext
{
    interface IEventSource
    {
        Type EventType { get; }

        IEventSource? Next { get; set; }

        bool TrySetResult(object? result);
    }

    sealed class EventTaskCompletionSource<T> : TaskCompletionSource<T>, IEventSource
    {
        public Type EventType => typeof(T);

        public IEventSource? Next { get; set; }

        bool IEventSource.TrySetResult(object? result) => this.TrySetResult((T)result!);
    }

    sealed class NamedQueue<TValue>
    {
        readonly Dictionary<string, Queue<TValue>> buffers = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string name, TValue value)
        {
            if (!this.buffers.TryGetValue(name, out Queue<TValue>? queue))
            {
                queue = new Queue<TValue>();
                this.buffers[name] = queue;
            }

            queue.Enqueue(value);
        }

        public bool TryTake(string name, [NotNullWhen(true)] out TValue? value)
        {
            if (this.buffers.TryGetValue(name, out Queue<TValue>? queue))
            {
                value = queue.Dequeue()!;
                if (queue.Count == 0)
                {
                    this.buffers.Remove(name);
                }

                return true;
            }

            value = default;
            return false;
        }

        public IEnumerable<(string EventName, TValue EventPayload)> TakeAll()
        {
            foreach ((string eventName, Queue<TValue> eventPayloads) in this.buffers)
            {
                foreach (TValue payload in eventPayloads)
                {
                    yield return (eventName, payload);
                }
            }

            this.buffers.Clear();
        }
    }
}
