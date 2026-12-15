// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.History;
using Microsoft.DurableTask.Worker.Actions;

namespace Microsoft.DurableTask.Worker.Execution;

/// <summary>
/// Native entity support for <see cref="NativeTaskOrchestrationContext"/>.
/// </summary>
sealed partial class NativeTaskOrchestrationContext
{
    sealed class NativeTaskOrchestrationEntityFeature : TaskOrchestrationEntityFeature
    {
        static readonly IReadOnlyList<EntityInstanceId> EmptyEntityList = [];

        readonly NativeTaskOrchestrationContext context;
        readonly Dictionary<string, TaskCompletionSource<EntityCallOutcome>> pendingCalls = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, EntityCallOutcome> bufferedCallOutcomes = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, TaskCompletionSource<bool>> pendingLocks = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> bufferedLockGrants = new(StringComparer.OrdinalIgnoreCase);

        bool lockAcquisitionPending;
        Guid? criticalSectionId;
        EntityInstanceId[]? criticalSectionLocks;
        HashSet<EntityInstanceId>? availableLocks;

        public NativeTaskOrchestrationEntityFeature(NativeTaskOrchestrationContext context)
        {
            this.context = context;
        }

        internal bool IsInsideCriticalSection => this.criticalSectionId is not null;

        public override async Task<IAsyncDisposable> LockEntitiesAsync(IEnumerable<EntityInstanceId> entityIds)
        {
            Check.NotNull(entityIds);

            EntityInstanceId[] sortedEntities = entityIds
                .Distinct()
                .OrderBy(static e => e.Name, StringComparer.Ordinal)
                .ThenBy(static e => e.Key, StringComparer.Ordinal)
                .ToArray();

            if (sortedEntities.Length == 0)
            {
                throw new ArgumentException("The list of entities to lock must not be empty.", nameof(entityIds));
            }

            if (this.IsInsideCriticalSection)
            {
                throw new InvalidOperationException("Must not enter another critical section from within a critical section.");
            }

            Guid newCriticalSectionId = this.context.NewGuid();
            string criticalSectionKey = newCriticalSectionId.ToString();

            this.criticalSectionId = newCriticalSectionId;
            this.criticalSectionLocks = sortedEntities;
            this.lockAcquisitionPending = true;

            this.context.EmitEntityLockRequest(criticalSectionKey, sortedEntities);

            await this.WaitForLockGrantAsync(criticalSectionKey);

            this.availableLocks = new HashSet<EntityInstanceId>(sortedEntities);
            this.lockAcquisitionPending = false;

            return new LockReleaser(this, newCriticalSectionId);
        }

        public override async Task<TResult> CallEntityAsync<TResult>(
            EntityInstanceId id,
            string operationName,
            object? input = null,
            CallEntityOptions? options = null)
        {
            Check.NotDefault(id);
            EntityCallOutcome outcome = await this.CallEntityInternalAsync(id, operationName, input);

            if (outcome.FailureDetails is not null)
            {
                throw new EntityOperationFailedException(id, operationName, outcome.FailureDetails);
            }

            return this.context.DataConverter.Deserialize<TResult>(outcome.Output)!;
        }

        public override async Task CallEntityAsync(
            EntityInstanceId id,
            string operationName,
            object? input = null,
            CallEntityOptions? options = null)
        {
            Check.NotDefault(id);
            EntityCallOutcome outcome = await this.CallEntityInternalAsync(id, operationName, input);

            if (outcome.FailureDetails is not null)
            {
                throw new EntityOperationFailedException(id, operationName, outcome.FailureDetails);
            }
        }

        public override Task SignalEntityAsync(
            EntityInstanceId id,
            string operationName,
            object? input = null,
            SignalEntityOptions? options = null)
        {
            Check.NotDefault(id);
            this.ValidateOperationTransition(id, oneWay: true);

            Guid requestId = this.context.NewGuid();
            string? serializedInput = this.context.DataConverter.Serialize(input);
            DateTimeOffset? scheduledTime = this.GetCappedScheduledTime(options?.SignalTime);

            this.context.EmitEntityOperationSignal(id, operationName, requestId.ToString(), serializedInput, scheduledTime);
            return Task.CompletedTask;
        }

        public override bool InCriticalSection([NotNullWhen(true)] out IReadOnlyList<EntityInstanceId>? entityIds)
        {
            if (this.IsInsideCriticalSection)
            {
                entityIds = this.availableLocks is not null ? this.availableLocks.ToList() : EmptyEntityList;
                return true;
            }

            entityIds = EmptyEntityList;
            return false;
        }

        internal bool ValidateSubOrchestrationTransition(out string? errorMessage)
        {
            if (this.IsInsideCriticalSection)
            {
                errorMessage = "While holding locks, cannot call suborchestrators.";
                return false;
            }

            errorMessage = null;
            return true;
        }

        internal void ExitCriticalSection(Guid? matchCriticalSectionId = null)
        {
            if (!this.IsInsideCriticalSection)
            {
                return;
            }

            if (matchCriticalSectionId is not null && matchCriticalSectionId != this.criticalSectionId)
            {
                return;
            }

            string csId = this.criticalSectionId!.Value.ToString();
            EntityInstanceId[] locks = this.criticalSectionLocks!;

            this.criticalSectionLocks = null;
            this.availableLocks = null;
            this.criticalSectionId = null;
            this.lockAcquisitionPending = false;

            foreach (EntityInstanceId entityId in locks)
            {
                this.context.EmitEntityUnlock(csId, entityId);
            }
        }

        internal void HandleLockGranted(EntityLockGrantedEvent grantedEvent)
        {
            if (this.pendingLocks.Remove(grantedEvent.CriticalSectionId, out TaskCompletionSource<bool>? tcs))
            {
                tcs.TrySetResult(true);
            }
            else
            {
                this.bufferedLockGrants.Add(grantedEvent.CriticalSectionId);
            }
        }

        internal void HandleOperationCompleted(EntityOperationCompletedEvent completedEvent)
        {
            EntityCallOutcome outcome = new(completedEvent.Output, FailureDetails: null);
            if (this.pendingCalls.Remove(completedEvent.RequestId, out TaskCompletionSource<EntityCallOutcome>? tcs))
            {
                tcs.TrySetResult(outcome);
            }
            else
            {
                this.bufferedCallOutcomes[completedEvent.RequestId] = outcome;
            }
        }

        internal void HandleOperationFailed(EntityOperationFailedEvent failedEvent)
        {
            TaskFailureDetails details = failedEvent.FailureDetails
                ?? new TaskFailureDetails("(unknown)", "Entity operation failed.", null, null, null);
            EntityCallOutcome outcome = new(Output: null, FailureDetails: details);
            if (this.pendingCalls.Remove(failedEvent.RequestId, out TaskCompletionSource<EntityCallOutcome>? tcs))
            {
                tcs.TrySetResult(outcome);
            }
            else
            {
                this.bufferedCallOutcomes[failedEvent.RequestId] = outcome;
            }
        }

        async Task<EntityCallOutcome> CallEntityInternalAsync(EntityInstanceId id, string operationName, object? input)
        {
            this.ValidateOperationTransition(id, oneWay: false);

            Guid requestId = this.context.NewGuid();
            string requestKey = requestId.ToString();
            string? serializedInput = this.context.DataConverter.Serialize(input);
            string? csId = this.criticalSectionId?.ToString();

            this.context.EmitEntityOperationCall(id, operationName, requestKey, serializedInput, scheduledTime: null, criticalSectionId: csId);

            EntityCallOutcome outcome = await this.WaitForCallOutcomeAsync(requestKey);

            if (this.IsInsideCriticalSection && !this.lockAcquisitionPending)
            {
                this.availableLocks!.Add(id);
            }

            return outcome;
        }

        Task<EntityCallOutcome> WaitForCallOutcomeAsync(string requestId)
        {
            if (this.bufferedCallOutcomes.Remove(requestId, out EntityCallOutcome? buffered))
            {
                return Task.FromResult(buffered);
            }

            TaskCompletionSource<EntityCallOutcome> tcs = new();
            this.pendingCalls[requestId] = tcs;
            return tcs.Task;
        }

        Task WaitForLockGrantAsync(string criticalSectionKey)
        {
            if (this.bufferedLockGrants.Remove(criticalSectionKey))
            {
                return Task.CompletedTask;
            }

            TaskCompletionSource<bool> tcs = new();
            this.pendingLocks[criticalSectionKey] = tcs;
            return tcs.Task;
        }

        void ValidateOperationTransition(EntityInstanceId target, bool oneWay)
        {
            if (!this.IsInsideCriticalSection)
            {
                return;
            }

            if (oneWay)
            {
                if (this.criticalSectionLocks!.Contains(target))
                {
                    throw new InvalidOperationException("Must not signal a locked entity from a critical section.");
                }

                return;
            }

            if (this.lockAcquisitionPending)
            {
                throw new InvalidOperationException("Must await the completion of the lock request prior to calling any entity.");
            }

            if (!this.availableLocks!.Remove(target))
            {
                if (this.criticalSectionLocks!.Contains(target))
                {
                    throw new InvalidOperationException("Must not call an entity from a critical section while a prior call to the same entity is still pending.");
                }

                throw new InvalidOperationException("Must not call an entity from a critical section if it is not one of the locked entities.");
            }
        }

        DateTimeOffset? GetCappedScheduledTime(DateTimeOffset? scheduledTime)
        {
            if (scheduledTime is null)
            {
                return null;
            }

            DateTimeOffset utcTime = scheduledTime.Value.ToUniversalTime();
            DateTimeOffset maxTime = new DateTimeOffset(this.context.CurrentUtcDateTime, TimeSpan.Zero)
                .Add(this.context.Options.MaximumTimerInterval);
            return utcTime > maxTime ? maxTime : utcTime;
        }

        sealed record EntityCallOutcome(string? Output, TaskFailureDetails? FailureDetails);

        sealed class LockReleaser : IAsyncDisposable
        {
            readonly NativeTaskOrchestrationEntityFeature feature;
            readonly Guid criticalSectionId;

            public LockReleaser(NativeTaskOrchestrationEntityFeature feature, Guid criticalSectionId)
            {
                this.feature = feature;
                this.criticalSectionId = criticalSectionId;
            }

            public ValueTask DisposeAsync()
            {
                this.feature.ExitCriticalSection(this.criticalSectionId);
                return default;
            }
        }
    }
}
