using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Immersive.Composition
{
    public sealed class CompositionComposer
    {
        private readonly object _sync = new object();
        private readonly Dictionary<CompositionOwnerId, ContributionState> _owners =
            new Dictionary<CompositionOwnerId, ContributionState>();
        private readonly Dictionary<ContentKey, PartRecord> _parts = new Dictionary<ContentKey, PartRecord>();
        private readonly Dictionary<ContentKey, CompositionOperationId> _latestOperationByKey =
            new Dictionary<ContentKey, CompositionOperationId>();
        private readonly Dictionary<ContentKey, SemaphoreSlim> _keyGates =
            new Dictionary<ContentKey, SemaphoreSlim>();
        private readonly Dictionary<CompositionOperationId, Operation> _activeOperations =
            new Dictionary<CompositionOperationId, Operation>();
        private readonly Dictionary<ContentKey, int> _keyOperationReferences =
            new Dictionary<ContentKey, int>();
        private readonly List<PendingRelease> _failedReleases = new List<PendingRelease>();
        private readonly SortedDictionary<long, CompositionDelta> _pendingDeltas =
            new SortedDictionary<long, CompositionDelta>();
        private readonly HashSet<ContentKey> _applyingKeys = new HashSet<ContentKey>();
        private readonly SemaphoreSlim _commitGate = new SemaphoreSlim(1, 1);
        private readonly CompositionContextId _contextId = new CompositionContextId(Guid.NewGuid());
        private static readonly AsyncLocal<ExecutionScope> ExecutingScope =
            new AsyncLocal<ExecutionScope>();

        private long _revision;
        private bool _closed;
        private bool _closing;
        private bool _closeAttemptRunning;
        private Task<CompositionResult> _closeTask;
        private CompositionResult _closeResult;
        private bool _publishingDeltas;
        private int _applicationThreadId;

        public event Action<CompositionDelta> Committed;

        public CompositionContextId ContextId => _contextId;

        public long Revision
        {
            get
            {
                lock (_sync)
                {
                    return _revision;
                }
            }
        }

        public CompositionContribution CreateContribution(CompositionOwnerId ownerId, int priority)
        {
            if (!ownerId.IsValid)
            {
                throw new ArgumentException("A valid owner ID is required.", nameof(ownerId));
            }

            lock (_sync)
            {
                if (_closed || _closing)
                {
                    throw new InvalidOperationException("The composition context is closed.");
                }

                if (_owners.ContainsKey(ownerId))
                {
                    throw new InvalidOperationException(
                        "A composition owner ID is reserved while an incarnation is open or has cleanup obligations.");
                }

                var contribution = new CompositionContribution(this, ownerId, priority);
                _owners.Add(ownerId, new ContributionState(contribution));
                return contribution;
            }
        }

        public Task<CompositionResult> CloseAsync(CancellationToken cancellationToken = default)
        {
            return CloseContextAsync(cancellationToken);
        }

        internal Task<CompositionResult> SetPartsAsync(
            CompositionContribution contribution,
            IEnumerable<PartDefinition> definitions,
            CancellationToken cancellationToken)
        {
            return SetPartsAsync(contribution, definitions, null, cancellationToken);
        }

        internal Task<CompositionResult> SetPartsAsync(
            CompositionContribution contribution,
            IEnumerable<PartDefinition> definitions,
            Func<bool> isTargetCurrent,
            CancellationToken cancellationToken)
        {
            if (definitions == null)
            {
                throw new ArgumentNullException(nameof(definitions));
            }

            var definitionList = new List<PartDefinition>();
            var seen = new HashSet<ContentKey>();
            foreach (PartDefinition definition in definitions)
            {
                if (definition == null)
                {
                    throw new ArgumentException("Part definitions cannot contain null entries.", nameof(definitions));
                }

                if (!seen.Add(definition.Key))
                {
                    return Task.FromResult(Immediate(
                        CompositionResultStatus.Rejected,
                        CompositionIssueCode.DuplicateContentKey,
                        definition.Key,
                        "A contribution cannot define the same content key more than once."));
                }

                definitionList.Add(definition);
            }

            if (definitionList.Count == 0)
            {
                return Task.FromResult(Immediate(
                    CompositionResultStatus.Rejected,
                    CompositionIssueCode.EmptyContributionUpdate,
                    default,
                    "At least one part definition is required."));
            }

            return ChangeContributionAsync(
                contribution, definitionList, null, false, isTargetCurrent, cancellationToken);
        }

        internal Task<CompositionResult> RemovePartAsync(
            CompositionContribution contribution,
            ContentKey key,
            CancellationToken cancellationToken)
        {
            return RemovePartAsync(contribution, key, null, cancellationToken);
        }

        internal Task<CompositionResult> RemovePartAsync(
            CompositionContribution contribution,
            ContentKey key,
            Func<bool> isTargetCurrent,
            CancellationToken cancellationToken)
        {
            if (!key.IsValid)
            {
                throw new ArgumentException("A valid content key is required.", nameof(key));
            }

            return ChangeContributionAsync(
                contribution, null, new[] { key }, false, isTargetCurrent, cancellationToken);
        }

        internal Task<CompositionResult> CloseContributionAsync(
            CompositionContribution contribution,
            CancellationToken cancellationToken)
        {
            return CloseContributionCoreAsync(contribution, cancellationToken);
        }

        private async Task<CompositionResult> CloseContributionCoreAsync(
            CompositionContribution contribution,
            CancellationToken cancellationToken)
        {
            if (contribution == null)
            {
                throw new ArgumentNullException(nameof(contribution));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Immediate(CompositionResultStatus.Cancelled, CompositionIssueCode.Cancelled, default,
                    "This caller stopped waiting to close the contribution.");
            }

            if (IsExecutingOwnerOnCurrentFlow(contribution.OwnerId))
            {
                return Immediate(CompositionResultStatus.Rejected, CompositionIssueCode.ReentrantMutation, default,
                    "A contribution owner cannot be closed from its active materializer or notification callback.");
            }

            try
            {
                await contribution.CloseGate.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return Immediate(CompositionResultStatus.Cancelled, CompositionIssueCode.Cancelled, default,
                    "This caller stopped waiting to close the contribution.");
            }

            try
            {
                if (contribution.IsClosed)
                {
                    return Result(CompositionResultStatus.NoChange, default, Revision, false, null, null);
                }

                CompositionResult result = await ChangeContributionAsync(
                    contribution, null, null, true, null, cancellationToken);

                if (result.Status == CompositionResultStatus.Cancelled ||
                    result.Issues.Any(issue => issue.Code == CompositionIssueCode.ComposerClosed ||
                                               issue.Code == CompositionIssueCode.OwnerClosed || issue.Code == CompositionIssueCode.ReentrantMutation))
                {
                    return result;
                }

                if (!await WaitForOwnerOperationsAsync(contribution.OwnerId, cancellationToken))
                {
                    return Immediate(CompositionResultStatus.Cancelled, CompositionIssueCode.Cancelled, default,
                        "This caller stopped waiting for operations and releases owned by the contribution.");
                }

                bool hasLateFailedRelease;
                lock (_sync)
                {
                    hasLateFailedRelease = !_closing && !_closed &&
                        _failedReleases.Any(release =>
                            release.Context.ContributionOwnerId == contribution.OwnerId);
                }

                if (hasLateFailedRelease &&
                    !result.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed))
                {
                    CompositionResult lateRetry = await ChangeContributionAsync(
                        contribution, null, null, true, null, cancellationToken);
                    if (lateRetry.Status == CompositionResultStatus.Cancelled ||
                        lateRetry.Issues.Any(issue => issue.Code == CompositionIssueCode.ComposerClosed ||
                                                      issue.Code == CompositionIssueCode.OwnerClosed || issue.Code == CompositionIssueCode.ReentrantMutation))
                    {
                        return lateRetry;
                    }

                    if (lateRetry.Issues.Count > 0)
                    {
                        var issues = new List<CompositionIssue>(result.Issues);
                        issues.AddRange(lateRetry.Issues);
                        result = Result(CompositionResultStatus.Degraded, lateRetry.OperationId,
                            lateRetry.Revision, result.EffectsMayHaveApplied || lateRetry.EffectsMayHaveApplied,
                            result.ChangedKeys.Concat(lateRetry.ChangedKeys), issues);
                    }
                }

                lock (_sync)
                {
                    if (_owners.TryGetValue(contribution.OwnerId, out ContributionState owner) &&
                        ReferenceEquals(owner.Handle, contribution) && owner.IsClosed)
                    {
                        bool stillContributesMaterialization = _parts.Values.Any(part =>
                            part.Winner.OwnerId == contribution.OwnerId);
                        bool releaseStillOwned = _failedReleases.Any(release =>
                            release.Context.ContributionOwnerId == contribution.OwnerId);
                        if (!stillContributesMaterialization && !releaseStillOwned)
                        {
                            _owners.Remove(contribution.OwnerId);
                            contribution.MarkClosed();
                        }
                    }
                }

                return result;
            }
            finally
            {
                contribution.CloseGate.Release();
            }
        }
        private bool IsExecutingOwnerOnCurrentFlow(CompositionOwnerId ownerId)
        {
            for (ExecutionScope scope = ExecutingScope.Value; scope != null; scope = scope.Parent)
            {
                if (scope.IsActive && ReferenceEquals(scope.Composer, this) &&
                    scope.Operation != null && scope.Operation.OwnerIds.Contains(ownerId))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsReentrantMutationOnCurrentFlow(
            CompositionOwnerId ownerId,
            ISet<ContentKey> lockKeys,
            bool closeOwner)
        {
            for (ExecutionScope scope = ExecutingScope.Value; scope != null; scope = scope.Parent)
            {
                if (!scope.IsActive || !ReferenceEquals(scope.Composer, this) || scope.Operation == null)
                {
                    continue;
                }

                if (scope.Operation.LockKeys.Overlaps(lockKeys) ||
                    (closeOwner && scope.Operation.OwnerIds.Contains(ownerId)))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsExecutingOnCurrentFlow()
        {
            for (ExecutionScope scope = ExecutingScope.Value; scope != null; scope = scope.Parent)
            {
                if (scope.IsActive && ReferenceEquals(scope.Composer, this))
                {
                    return true;
                }
            }

            return false;
        }

        private ExecutionScope EnterExecutionScope(Operation operation = null)
        {
            var scope = new ExecutionScope(this, ExecutingScope.Value, operation);
            ExecutingScope.Value = scope;
            return scope;
        }

        private static void ExitExecutionScope(ExecutionScope scope)
        {
            scope.Deactivate();
            ExecutingScope.Value = scope.Parent;
        }

        private async Task<bool> WaitForOwnerOperationsAsync(
            CompositionOwnerId ownerId,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                Task[] operations;
                lock (_sync)
                {
                    operations = _activeOperations.Values
                        .Where(operation => operation.OwnerIds.Contains(ownerId))
                        .Select(operation => operation.Completion.Task)
                        .ToArray();
                }

                if (operations.Length == 0)
                {
                    return true;
                }

                Task drain = Task.WhenAll(operations);
                if (!cancellationToken.CanBeCanceled)
                {
                    await drain;
                    continue;
                }

                Task cancellation = Task.Delay(Timeout.Infinite, cancellationToken);
                if (await Task.WhenAny(drain, cancellation) != drain)
                {
                    return false;
                }

                await drain;
            }
        }

        private async Task<CompositionResult> CloseContextAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Immediate(CompositionResultStatus.Cancelled, CompositionIssueCode.Cancelled, default,
                    "The context close was cancelled before closing began.");
            }

            if (IsExecutingOnCurrentFlow())
            {
                return Immediate(CompositionResultStatus.Rejected, CompositionIssueCode.ReentrantMutation, default,
                    "A composition context cannot be closed from one of its materializer or notification callbacks.");
            }

            TaskCompletionSource<CompositionResult> closeAttempt = null;
            Operation[] operationsToDrain = null;
            Task<CompositionResult> sharedCloseTask;
            bool retryOnly = false;
            lock (_sync)
            {
                if (_closed && _failedReleases.Count == 0)
                {
                    return _closeResult ?? Result(CompositionResultStatus.NoChange, default, _revision, false, null, null);
                }

                if (_closeAttemptRunning)
                {
                    sharedCloseTask = _closeTask;
                }
                else
                {
                    retryOnly = _closed;
                    if (!retryOnly)
                    {
                        _closing = true;
                    }

                    _closeAttemptRunning = true;
                    closeAttempt = new TaskCompletionSource<CompositionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _closeTask = sharedCloseTask = closeAttempt.Task;
                    operationsToDrain = retryOnly ? Array.Empty<Operation>() : _activeOperations.Values.ToArray();
                }
            }

            if (closeAttempt != null)
            {
                List<CompositionIssue> cancellationIssues = retryOnly
                    ? new List<CompositionIssue>()
                    : CancelOperations(operationsToDrain.Select(operation => operation.Cancellation));
                _ = RunCloseAttemptAsync(closeAttempt, operationsToDrain, cancellationIssues, retryOnly);
            }

            return await WaitForCloseAttemptAsync(sharedCloseTask, cancellationToken);
        }

        private async Task<CompositionResult> WaitForCloseAttemptAsync(
            Task<CompositionResult> closeTask,
            CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                return await closeTask;
            }

            var cancellation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(state =>
                   ((TaskCompletionSource<bool>)state).TrySetResult(true), cancellation))
            {
                Task completed = await Task.WhenAny(closeTask, cancellation.Task);
                if (ReferenceEquals(completed, closeTask) && !cancellationToken.IsCancellationRequested)
                {
                    return await closeTask;
                }
            }

            return Immediate(CompositionResultStatus.Cancelled, CompositionIssueCode.Cancelled, default,
                "This caller stopped waiting; the shared context close continues.");
        }

        private async Task RunCloseAttemptAsync(
            TaskCompletionSource<CompositionResult> closeAttempt,
            Operation[] operationsToDrain,
            List<CompositionIssue> cancellationIssues,
            bool retryOnly)
        {
            try
            {
                if (retryOnly)
                {
                    List<CompositionIssue> retryIssues = await RetryFailedReleasesAsync(null);
                    CompositionResult retryResult;
                    lock (_sync)
                    {
                        CompositionResult previous = _closeResult;
                        var retainedIssues = previous?.Issues
                            .Where(issue => issue.Code != CompositionIssueCode.ReleaseFailed &&
                                            issue.Code != CompositionIssueCode.ReleasePending)
                            .ToList() ?? new List<CompositionIssue>();
                        retainedIssues.AddRange(retryIssues);
                        retryResult = Result(
                            retainedIssues.Count == 0 ? CompositionResultStatus.NoChange : CompositionResultStatus.Degraded,
                            previous?.OperationId ?? default,
                            _revision,
                            previous?.EffectsMayHaveApplied ?? false,
                            previous?.ChangedKeys,
                            retainedIssues);
                        _closeResult = retryResult;
                        _closeAttemptRunning = false;
                        if (_failedReleases.Count > 0)
                        {
                            _closeTask = null;
                        }
                    }

                    closeAttempt.TrySetResult(retryResult);
                    return;
                }

                await Task.WhenAll(operationsToDrain.Select(operation => operation.Completion.Task));
                var issues = new List<CompositionIssue>(cancellationIssues);
                foreach (Operation operation in operationsToDrain)
                {
                    CompositionResult drainedResult = await operation.Completion.Task;
                    issues.AddRange(drainedResult.Issues.Where(issue =>
                        issue.Code == CompositionIssueCode.ReleasePending ||
                        issue.Code == CompositionIssueCode.ReleaseFailed));
                }
                issues.AddRange(await RetryFailedReleasesAsync(null));
                bool deferCloseReleases;
                lock (_sync)
                {
                    deferCloseReleases = _failedReleases.Count > 0;
                }

                Operation closeOperation;
                CompositionResult result = null;
                lock (_sync)
                {
                    Dictionary<ContentKey, Winner> oldWinners = ResolveWinners(
                        _owners, out List<CompositionIssue> oldWinnerIssues);
                    var oldDefinitions = DefinitionsFromWinners(oldWinners);
                    Dictionary<ContentKey, PartDefinition> oldParts = DefinitionsFromParts(_parts);
                    MergeDefinitions(oldDefinitions, oldParts);

                    foreach (ContributionState owner in _owners.Values)
                    {
                        owner.Handle.MarkClosed();
                    }
                    _owners.Clear();
                    var newWinners = new Dictionary<ContentKey, Winner>();
                    var seeds = GetWinnerChanges(oldWinners, newWinners);
                    foreach (ContentKey key in _parts.Keys)
                    {
                        seeds.Add(key);
                    }

                    foreach (ContentKey key in _latestOperationByKey.Keys)
                    {
                        seeds.Add(key);
                    }

                    HashSet<ContentKey> actionKeys = CompositionGraph.ExpandDependents(
                        seeds,
                        oldDefinitions,
                        new Dictionary<ContentKey, PartDefinition>(),
                        oldParts);
                    HashSet<ContentKey> lockKeys = CompositionGraph.ExpandDependencyClosure(
                        actionKeys,
                        oldDefinitions,
                        oldParts);
                    if (lockKeys.Count == 0)
                    {
                        closeOperation = null;
                        issues.AddRange(oldWinnerIssues);
                        result = Result(issues.Count == 0
                                ? CompositionResultStatus.NoChange
                                : CompositionResultStatus.Degraded,
                            default, _revision, false, null, issues);
                    }
                    else
                    {
                        closeOperation = CreateOperation(
                            default,
                            actionKeys,
                            lockKeys,
                            new Dictionary<ContentKey, Winner>(),
                            Array.Empty<CompositionIssue>(),
                            true,
                            null,
                            CancellationToken.None,
                            new List<CancellationTokenSource>());
                        closeOperation.DeferPendingReleases = deferCloseReleases;
                    }
                }

                if (closeOperation != null)
                {
                    result = await ExecuteOperationAsync(closeOperation);
                    if (issues.Count > 0)
                    {
                        issues.InsertRange(0, result.Issues);
                        result = Result(CompositionResultStatus.Degraded, result.OperationId, result.Revision,
                            result.EffectsMayHaveApplied, result.ChangedKeys, issues);
                    }
                }

                bool hasFailedReleases;
                lock (_sync)
                {
                    hasFailedReleases = _failedReleases.Count > 0;
                    bool detachFailed = closeOperation != null && closeOperation.HasDetachFailure;
                    bool uncertainDetach = closeOperation != null && closeOperation.HasUncertainDetachFailure;
                    bool retryableDetach = detachFailed && !uncertainDetach;
                    bool terminal = uncertainDetach || (!hasFailedReleases && !retryableDetach);
                    _closeResult = result;
                    _closed = terminal;
                    _closeAttemptRunning = false;
                    if (!terminal)
                    {
                        _closeTask = null;
                    }
                }

                closeAttempt.TrySetResult(result);
            }
            catch (Exception exception)
            {
                lock (_sync)
                {
                    _closeAttemptRunning = false;
                    _closeTask = null;
                }

                closeAttempt.TrySetException(exception);
            }
        }

        private Task<CompositionResult> ChangeContributionAsync(
            CompositionContribution contribution,
            IReadOnlyList<PartDefinition> definitionsToSet,
            IReadOnlyCollection<ContentKey> keysToRemove,
            bool closeOwner,
            Func<bool> isTargetCurrent,
            CancellationToken cancellationToken)
        {
            if (contribution == null)
            {
                throw new ArgumentNullException(nameof(contribution));
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(Immediate(CompositionResultStatus.Cancelled, CompositionIssueCode.Cancelled, default,
                    "The operation was cancelled before changing contribution intent."));
            }

            ContributionState observedOwner = null;
            if (!closeOwner && isTargetCurrent != null)
            {
                lock (_sync)
                {
                    if (_owners.TryGetValue(contribution.OwnerId, out ContributionState owner) &&
                        ReferenceEquals(owner.Handle, contribution) && !owner.IsTargetInvalidated)
                    {
                        owner.IsTargetCurrent ??= isTargetCurrent;
                        observedOwner = owner;
                    }
                }
            }

            if (!IsExternalTargetCurrent(isTargetCurrent, out string externalTargetIssue))
            {
                if (observedOwner != null)
                {
                    InvalidateContributionTarget(observedOwner);
                }

                InvalidateStaleContributionTargets();
                return Task.FromResult(Immediate(
                    CompositionResultStatus.Stale,
                    CompositionIssueCode.StaleOperation,
                    default,
                    $"The caller's exact external target is no longer current. {externalTargetIssue}"));
            }

            List<CompositionIssue> targetInvalidationIssues = InvalidateStaleContributionTargets();

            Operation operation;
            List<CancellationTokenSource> cancellations;
            Func<bool> effectiveTargetGuard;
            lock (_sync)
            {
                if (_closed || _closing)
                {
                    return Task.FromResult(Immediate(CompositionResultStatus.Rejected, CompositionIssueCode.ComposerClosed, default,
                        "The composition context is closed."));
                }

                if (_applicationThreadId == Thread.CurrentThread.ManagedThreadId && !closeOwner)
                {
                    return Task.FromResult(Immediate(CompositionResultStatus.Rejected, CompositionIssueCode.ReentrantMutation, default,
                        "Contribution changes are rejected during a materializer application callback."));
                }

                if (!_owners.TryGetValue(contribution.OwnerId, out ContributionState owner) ||
                    !ReferenceEquals(owner.Handle, contribution))
                {
                    return Task.FromResult(Immediate(CompositionResultStatus.Rejected, CompositionIssueCode.OwnerClosed, default,
                        "The contribution owner is not open in this composition context."));
                }

                bool ownerWasClosed = owner.IsClosed;

                if (!closeOwner && owner.IsClosed)
                {
                    return Task.FromResult(Immediate(CompositionResultStatus.Rejected, CompositionIssueCode.OwnerClosed, default,
                        "The contribution owner is closed and may only retry cleanup."));
                }

                if (!closeOwner && owner.IsTargetInvalidated)
                {
                    return Task.FromResult(Immediate(CompositionResultStatus.Stale,
                        CompositionIssueCode.StaleOperation, default,
                        "This contribution's external target was invalidated and cannot accept further intent."));
                }

                if (!closeOwner && isTargetCurrent != null)
                {
                    owner.IsTargetCurrent ??= isTargetCurrent;
                }

                effectiveTargetGuard = closeOwner ? null : isTargetCurrent ?? owner.IsTargetCurrent;

                if (!closeOwner && keysToRemove != null)
                {
                    for (int i = 0; i < keysToRemove.Count; i++)
                    {
                        if (!owner.Entries.ContainsKey(keysToRemove.ElementAt(i)))
                        {
                            ContentKey key = keysToRemove.ElementAt(i);
                            return Task.FromResult(Immediate(CompositionResultStatus.Rejected,
                                CompositionIssueCode.OwnerDoesNotContributeKey, key,
                                "This contribution does not own an intent for the requested key."));
                        }
                    }
                }

                Dictionary<ContentKey, Winner> oldWinners = ResolveWinners(_owners, out _);
                Dictionary<ContentKey, PartDefinition> oldDefinitions = DefinitionsFromWinners(oldWinners);
                Dictionary<ContentKey, PartDefinition> oldParts = DefinitionsFromParts(_parts);
                MergeDefinitions(oldDefinitions, oldParts);

                var rollbackEntries = new Dictionary<ContentKey, PartDefinition>();
                var absentEntries = new HashSet<ContentKey>();
                if (closeOwner)
                {
                    foreach (KeyValuePair<ContentKey, PartDefinition> pair in owner.Entries)
                    {
                        rollbackEntries.Add(pair.Key, pair.Value);
                    }
                }
                else
                {
                    if (definitionsToSet != null)
                    {
                        for (int i = 0; i < definitionsToSet.Count; i++)
                        {
                            ContentKey key = definitionsToSet[i].Key;
                            if (owner.Entries.TryGetValue(key, out PartDefinition prior))
                            {
                                rollbackEntries[key] = prior;
                            }
                            else
                            {
                                absentEntries.Add(key);
                            }

                            owner.Entries[key] = definitionsToSet[i];
                        }
                    }

                    if (keysToRemove != null)
                    {
                        foreach (ContentKey key in keysToRemove)
                        {
                            if (owner.Entries.TryGetValue(key, out PartDefinition prior))
                            {
                                rollbackEntries[key] = prior;
                                owner.Entries.Remove(key);
                            }
                        }
                    }
                }

                if (closeOwner)
                {
                    owner.IsClosed = true;
                }

                Dictionary<ContentKey, Winner> newWinners = ResolveWinners(_owners, out List<CompositionIssue> winnerIssues);
                Dictionary<ContentKey, PartDefinition> newDefinitions = DefinitionsFromWinners(newWinners);
                Dictionary<ContentKey, PartDefinition> currentParts = DefinitionsFromParts(_parts);
                var seeds = GetWinnerChanges(oldWinners, newWinners);

                if (closeOwner)
                {
                    if (!owner.IsTargetInvalidated)
                    {
                        seeds.UnionWith(owner.Entries.Keys);
                    }

                    foreach (KeyValuePair<ContentKey, PartRecord> pair in _parts)
                    {
                        if (pair.Value.Winner.OwnerId == contribution.OwnerId)
                        {
                            seeds.Add(pair.Key);
                        }
                    }
                }

                if (definitionsToSet != null)
                {
                    for (int i = 0; i < definitionsToSet.Count; i++)
                    {
                        ContentKey key = definitionsToSet[i].Key;
                        if (newWinners.TryGetValue(key, out Winner winner) && !PartMatches(_parts, key, winner))
                        {
                            seeds.Add(key);
                        }
                    }
                }

                HashSet<ContentKey> actionKeys = CompositionGraph.ExpandDependents(
                    seeds,
                    oldDefinitions,
                    newDefinitions,
                    currentParts);
                HashSet<ContentKey> lockKeys = CompositionGraph.ExpandDependencyClosure(
                    actionKeys,
                    oldDefinitions,
                    newDefinitions,
                    currentParts);

                if (IsReentrantMutationOnCurrentFlow(contribution.OwnerId, lockKeys, closeOwner))
                {
                    if (closeOwner)
                    {
                        owner.IsClosed = ownerWasClosed;
                    }
                    else
                    {
                        RestoreEntries(owner, rollbackEntries, absentEntries);
                    }

                    return Task.FromResult(Immediate(CompositionResultStatus.Rejected,
                        CompositionIssueCode.ReentrantMutation,
                        default,
                        "A contribution mutation cannot overlap the Composer operation invoking its callback."));
                }

                if (!closeOwner)
                {
                    CompositionGraphValidation validation = CompositionGraph.Validate(newDefinitions, winnerIssues);
                    List<CompositionIssue> relevantIssues = FilterIssues(validation.Issues, lockKeys);
                    bool hasInvalidRelevantKey = validation.InvalidKeys.Any(lockKeys.Contains);
                    if (hasInvalidRelevantKey)
                    {
                        RestoreEntries(owner, rollbackEntries, absentEntries);
                        return Task.FromResult(Result(CompositionResultStatus.Rejected, default, _revision, false, null, relevantIssues));
                    }

                    if (actionKeys.Any(_applyingKeys.Contains) || lockKeys.Any(_applyingKeys.Contains))
                    {
                        RestoreEntries(owner, rollbackEntries, absentEntries);
                        return Task.FromResult(Immediate(CompositionResultStatus.Rejected, CompositionIssueCode.Busy, default,
                            "A related key is in its synchronous application phase."));
                    }
                }

                CompositionGraphValidation targetValidation = CompositionGraph.Validate(newDefinitions, winnerIssues);
                List<CompositionIssue> targetIssues = FilterIssues(targetValidation.Issues, lockKeys);
                var targets = new Dictionary<ContentKey, Winner>();
                foreach (KeyValuePair<ContentKey, Winner> pair in newWinners)
                {
                    if (!targetValidation.InvalidKeys.Contains(pair.Key))
                    {
                        targets.Add(pair.Key, pair.Value);
                    }
                }

                List<PendingRelease> retryReleases = closeOwner
                    ? TakeFailedReleasesLocked(null)
                    : new List<PendingRelease>();
                if (actionKeys.Count == 0 && retryReleases.Count == 0)
                {
                    return Task.FromResult(Result(
                        closeOwner ? CompositionResultStatus.NoChange : CompositionResultStatus.NoChange,
                        default,
                        _revision,
                        false,
                        null,
                        null));
                }

                Operation[] operationsToDrainBeforeRelease = _activeOperations.Values.Where(active =>
                    active.LockKeys.Overlaps(lockKeys) ||
                    (closeOwner && active.OwnerIds.Contains(contribution.OwnerId))).ToArray();

                cancellations = new List<CancellationTokenSource>();
                operation = CreateOperation(
                    contribution.OwnerId,
                    actionKeys,
                    lockKeys,
                    targets,
                    targetIssues,
                    false,
                    effectiveTargetGuard,
                    cancellationToken,
                    cancellations,
                    retryReleases);
                operation.OperationsToDrainBeforeRelease.AddRange(operationsToDrainBeforeRelease);
            }

            operation.CancellationIssues.AddRange(CancelOperations(cancellations));
            operation.CancellationIssues.AddRange(targetInvalidationIssues);
            return ExecuteOperationAsync(operation);
        }

        private Operation CreateOperation(
            CompositionOwnerId initiatingOwnerId,
            HashSet<ContentKey> actionKeys,
            HashSet<ContentKey> lockKeys,
            Dictionary<ContentKey, Winner> targets,
            IReadOnlyList<CompositionIssue> graphIssues,
            bool closeContext,
            Func<bool> isTargetCurrent,
            CancellationToken cancellationToken,
            ICollection<CancellationTokenSource> cancellations,
            IReadOnlyList<PendingRelease> retryReleases = null)
        {
            var operationId = new CompositionOperationId(Guid.NewGuid());
            var guardedTargets = new List<ContributionState>();
            var guardedOwnerIds = new HashSet<CompositionOwnerId>();
            var referencedOwnerIds = new HashSet<CompositionOwnerId>();
            if (initiatingOwnerId.IsValid)
            {
                referencedOwnerIds.Add(initiatingOwnerId);
            }

            foreach (ContentKey key in lockKeys)
            {
                if (_parts.TryGetValue(key, out PartRecord part) && part.Winner.OwnerId.IsValid)
                {
                    referencedOwnerIds.Add(part.Winner.OwnerId);
                }

                if (targets.TryGetValue(key, out Winner target) && target.OwnerId.IsValid)
                {
                    referencedOwnerIds.Add(target.OwnerId);
                }
            }

            if (retryReleases != null)
            {
                foreach (PendingRelease release in retryReleases)
                {
                    if (release.Context.ContributionOwnerId.IsValid)
                    {
                        referencedOwnerIds.Add(release.Context.ContributionOwnerId);
                    }
                }
            }
            if (initiatingOwnerId.IsValid)
            {
                guardedOwnerIds.Add(initiatingOwnerId);
            }

            foreach (ContentKey key in lockKeys)
            {
                if (!targets.TryGetValue(key, out Winner winner) ||
                    guardedOwnerIds.Contains(winner.OwnerId) ||
                    !_owners.TryGetValue(winner.OwnerId, out ContributionState owner) ||
                    owner.IsTargetInvalidated || owner.IsTargetCurrent == null)
                {
                    continue;
                }

                guardedOwnerIds.Add(winner.OwnerId);
                guardedTargets.Add(owner);
            }

            foreach (ContentKey key in lockKeys)
            {
                if (_latestOperationByKey.TryGetValue(key, out CompositionOperationId previousId) &&
                    _activeOperations.TryGetValue(previousId, out Operation previousOperation) &&
                    !cancellations.Contains(previousOperation.Cancellation))
                {
                    cancellations.Add(previousOperation.Cancellation);
                }

                _latestOperationByKey[key] = operationId;
                _keyOperationReferences.TryGetValue(key, out int referenceCount);
                _keyOperationReferences[key] = referenceCount + 1;
            }

            var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var operation = new Operation(
                operationId,
                initiatingOwnerId,
                new HashSet<ContentKey>(actionKeys),
                new HashSet<ContentKey>(lockKeys),
                new Dictionary<ContentKey, Winner>(targets),
                new List<CompositionIssue>(graphIssues),
                closeContext,
                isTargetCurrent,
                guardedTargets,
                referencedOwnerIds,
                source,
                retryReleases);
            _activeOperations[operationId] = operation;
            return operation;
        }

        private List<CompositionIssue> InvalidateStaleContributionTargets()
        {
            ContributionState[] guardedOwners;
            lock (_sync)
            {
                guardedOwners = _owners.Values
                    .Where(owner => !owner.IsTargetInvalidated && owner.IsTargetCurrent != null)
                    .ToArray();
            }

            var issues = new List<CompositionIssue>();
            foreach (ContributionState owner in guardedOwners)
            {
                if (!IsExternalTargetCurrent(owner.IsTargetCurrent, out _))
                {
                    issues.AddRange(InvalidateContributionTarget(owner));
                }
            }

            return issues;
        }

        private List<CompositionIssue> InvalidateContributionTarget(ContributionState observedOwner)
        {
            var cancellations = new List<CancellationTokenSource>();
            lock (_sync)
            {
                if (_closed || _closing || observedOwner == null ||
                    !_owners.TryGetValue(observedOwner.Handle.OwnerId, out ContributionState owner) ||
                    !ReferenceEquals(owner, observedOwner) || owner.IsTargetInvalidated)
                {
                    return new List<CompositionIssue>();
                }

                Dictionary<ContentKey, Winner> oldWinners = ResolveWinners(_owners, out _);
                owner.IsTargetInvalidated = true;
                Dictionary<ContentKey, Winner> newWinners = ResolveWinners(_owners, out _);
                Dictionary<ContentKey, PartDefinition> oldDefinitions = DefinitionsFromWinners(oldWinners);
                Dictionary<ContentKey, PartDefinition> newDefinitions = DefinitionsFromWinners(newWinners);
                Dictionary<ContentKey, PartDefinition> currentParts = DefinitionsFromParts(_parts);
                MergeDefinitions(oldDefinitions, currentParts);
                MergeDefinitions(newDefinitions, currentParts);
                HashSet<ContentKey> seeds = GetWinnerChanges(oldWinners, newWinners);
                seeds.UnionWith(owner.Entries.Keys);
                foreach (KeyValuePair<ContentKey, PartRecord> pair in _parts)
                {
                    if (pair.Value.Winner.OwnerId == owner.Handle.OwnerId)
                    {
                        seeds.Add(pair.Key);
                    }
                }

                HashSet<ContentKey> actionKeys = CompositionGraph.ExpandDependents(
                    seeds,
                    oldDefinitions,
                    newDefinitions,
                    currentParts);
                HashSet<ContentKey> lockKeys = CompositionGraph.ExpandDependencyClosure(
                    actionKeys,
                    oldDefinitions,
                    newDefinitions,
                    currentParts);
                lockKeys.UnionWith(seeds);

                foreach (ContentKey key in lockKeys)
                {
                    if (_latestOperationByKey.TryGetValue(key, out CompositionOperationId currentId) &&
                        _activeOperations.TryGetValue(currentId, out Operation currentOperation) &&
                        !cancellations.Contains(currentOperation.Cancellation))
                    {
                        cancellations.Add(currentOperation.Cancellation);
                    }

                    if (_keyOperationReferences.TryGetValue(key, out int referenceCount) && referenceCount > 0)
                    {
                        _latestOperationByKey[key] = new CompositionOperationId(Guid.NewGuid());
                    }
                    else
                    {
                        _latestOperationByKey.Remove(key);
                        _keyGates.Remove(key);
                    }
                }
            }

            return CancelOperations(cancellations);
        }

        private async Task<CompositionResult> ExecuteOperationAsync(Operation operation)
        {
            ExecutionScope executionScope = EnterExecutionScope(operation);
            CompositionResult result = null;
            try
            {
                result = await ExecuteOperationCoreAsync(operation);
                var notificationIssues = new List<CompositionIssue>();
                try
                {
                    notificationIssues.AddRange(DrainPendingDeltas());
                }
                catch (Exception exception)
                {
                    notificationIssues.Add(new CompositionIssue(
                        CompositionIssueCode.NotificationFailed,
                        default,
                        exception.Message));
                }

                if (operation.OperationsToDrainBeforeRelease.Count > 0)
                {
                    await Task.WhenAll(operation.OperationsToDrainBeforeRelease.Select(prior => prior.Completion.Task));
                }

                List<CompositionIssue> releaseIssues =
                    await RetryReleaseHandlesAsync(operation.RetryReleases);
                bool retryFailed = releaseIssues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed);
                PendingRelease outstandingRelease = null;
                lock (_sync)
                {
                    if (_failedReleases.Count > 0)
                    {
                        outstandingRelease = _failedReleases[0];
                    }
                }
                bool hasUnresolvedRelease = outstandingRelease != null;
                bool deferPendingReleases = operation.DeferPendingReleases || retryFailed ||
                    (hasUnresolvedRelease && operation.PendingReleases.Count > 0);
                if (deferPendingReleases)
                {
                    if (hasUnresolvedRelease && !retryFailed && !operation.DeferPendingReleases &&
                        operation.PendingReleases.Count > 0)
                    {
                        releaseIssues.Add(new CompositionIssue(CompositionIssueCode.ReleaseFailed,
                            outstandingRelease.Key,
                            "Current releases were deferred until an earlier Composer-owned release succeeds."));
                    }
                    DeferPendingReleases(operation);
                }
                else
                {
                    releaseIssues.AddRange(await ReleasePendingAsync(operation));
                }
                if (notificationIssues.Count > 0 || releaseIssues.Count > 0)
                {
                    var issues = new List<CompositionIssue>(result.Issues);
                    issues.AddRange(notificationIssues);
                    issues.AddRange(releaseIssues);
                    result = Result(CompositionResultStatus.Degraded, operation.Id, result.Revision,
                        result.EffectsMayHaveApplied, result.ChangedKeys, issues);
                }

                return result;
            }
            finally
            {
                lock (_sync)
                {
                    _activeOperations.Remove(operation.Id);
                    ReleaseOperationKeyReferencesLocked(operation);
                }

                operation.Cancellation.Dispose();
                ExitExecutionScope(executionScope);
                operation.Completion.TrySetResult(result ??
                    Result(CompositionResultStatus.Faulted, operation.Id, Revision, false, null, null));
            }
        }

        private async Task<CompositionResult> ExecuteOperationCoreAsync(Operation operation)
        {
            var acquiredGates = new List<SemaphoreSlim>();
            var staged = new Dictionary<ContentKey, StagedPart>();
            var issues = new List<CompositionIssue>(operation.GraphIssues);
            issues.AddRange(operation.CancellationIssues);
            var effects = new HashSet<ContentKey>();
            var detached = new HashSet<ContentKey>();
            var uncertainDetach = new HashSet<ContentKey>();
            var applied = new Dictionary<ContentKey, PartRecord>();
            var uncertainApply = new Dictionary<ContentKey, PartRecord>();
            Dictionary<ContentKey, PartRecord> previousParts = new Dictionary<ContentKey, PartRecord>();
            bool commitGateAcquired = false;
            bool applicationStarted = false;
            CompositionResult result = null;

            try
            {
                foreach (ContentKey key in operation.LockKeys.OrderBy(item => item))
                {
                    SemaphoreSlim gate = GetKeyGate(key);
                    await gate.WaitAsync(operation.Token);
                    acquiredGates.Add(gate);
                }

                if (!IsOperationTargetsCurrent(operation, out string targetAfterGateIssue))
                {
                    result = Result(CompositionResultStatus.Stale, operation.Id, Revision, false, null,
                        AddIssue(issues, CompositionIssueCode.StaleOperation, default,
                            $"An exact external target became stale before preparation. {targetAfterGateIssue}"));
                    return result;
                }

                if (!IsOperationCurrent(operation))
                {
                    result = Result(CompositionResultStatus.Stale, operation.Id, Revision, false, null,
                        AddIssue(issues, CompositionIssueCode.StaleOperation, default, "A newer operation owns this key closure."));
                    return result;
                }

                lock (_sync)
                {
                    foreach (ContentKey key in operation.ActionKeys)
                    {
                        if (_parts.TryGetValue(key, out PartRecord record))
                        {
                            previousParts.Add(key, record);
                        }
                    }
                }

                List<ContentKey> targetOrder = TopologicalTargetOrder(operation);
                foreach (ContentKey key in targetOrder)
                {
                    Winner target = operation.Targets[key];
                    var context = CreateContext(operation, target.OwnerId, key);
                    PartPreparationResult preparation;
                    try
                    {
                        preparation = await target.Definition.Materializer.PrepareAsync(
                            target.Definition,
                            context,
                            operation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        result = await FinishBeforeEffectsAsync(
                            operation,
                            staged,
                            issues,
                            operation.Token.IsCancellationRequested
                                ? CompositionResultStatus.Cancelled
                                : CompositionResultStatus.Stale,
                            CompositionIssueCode.Cancelled,
                            key,
                            "Part preparation was cancelled.");
                        return result;
                    }
                    catch (Exception exception)
                    {
                        result = await FinishBeforeEffectsAsync(
                            operation, staged, issues, CompositionResultStatus.Faulted,
                            CompositionIssueCode.PreparationFailed, key, exception.Message);
                        return result;
                    }

                    if (preparation == null || !preparation.Succeeded || preparation.Materialization == null)
                    {
                        string message = preparation == null ? "The materializer returned no preparation result." : preparation.Issue;
                        result = await FinishBeforeEffectsAsync(
                            operation, staged, issues, CompositionResultStatus.Faulted,
                            CompositionIssueCode.PreparationFailed, key, message);
                        return result;
                    }

                    staged.Add(key, new StagedPart(target, preparation.Materialization, context));
                    string targetAfterPrepareIssue = string.Empty;
                    bool targetsCurrent = IsOperationTargetsCurrent(operation, out targetAfterPrepareIssue);
                    if (!targetsCurrent || !IsOperationCurrent(operation))
                    {
                        result = await FinishBeforeEffectsAsync(
                            operation, staged, issues, CompositionResultStatus.Stale,
                            CompositionIssueCode.StaleOperation, key,
                            string.IsNullOrEmpty(targetAfterPrepareIssue)
                                ? "The prepared result no longer matches its exact owner, key, operation and external target."
                                : $"The prepared result no longer matches its exact owner, key, operation and external target. {targetAfterPrepareIssue}");
                        return result;
                    }
                }

                if (operation.Token.IsCancellationRequested)
                {
                    result = await FinishBeforeEffectsAsync(
                        operation, staged, issues,
                        IsOperationCurrent(operation) ? CompositionResultStatus.Cancelled : CompositionResultStatus.Stale,
                        CompositionIssueCode.Cancelled, default,
                        "The operation was cancelled before application.");
                    return result;
                }

                try
                {
                    await _commitGate.WaitAsync(operation.Token);
                    commitGateAcquired = true;
                }
                catch (OperationCanceledException)
                {
                    result = await FinishBeforeEffectsAsync(
                        operation, staged, issues,
                        IsOperationCurrent(operation) ? CompositionResultStatus.Cancelled : CompositionResultStatus.Stale,
                        CompositionIssueCode.Cancelled, default,
                        "The operation was cancelled before the serialized commit boundary.");
                    return result;
                }

                if (!IsOperationTargetsCurrent(operation, out string targetBeforeApplicationIssue))
                {
                    ExitApplicationPhase(operation, ref applicationStarted, ref commitGateAcquired);
                    result = await FinishBeforeEffectsAsync(
                        operation,
                        staged,
                        issues,
                        CompositionResultStatus.Stale,
                        CompositionIssueCode.StaleOperation,
                        default,
                        $"An exact external target in the affected key closure became stale before application. {targetBeforeApplicationIssue}");
                    return result;
                }

                lock (_sync)
                {
                    if (!IsOperationCurrentLocked(operation))
                    {
                        result = Result(CompositionResultStatus.Stale, operation.Id, _revision, false, null,
                            AddIssue(issues, CompositionIssueCode.StaleOperation, default,
                                "The desired target changed before application."));
                    }
                    else
                    {
                        foreach (ContentKey key in operation.ActionKeys)
                        {
                            _applyingKeys.Add(key);
                        }

                        _applicationThreadId = Thread.CurrentThread.ManagedThreadId;
                        applicationStarted = true;
                    }
                }

                if (result != null)
                {
                    ExitApplicationPhase(operation, ref applicationStarted, ref commitGateAcquired);
                    result = await FinishBeforeEffectsAsync(
                        operation, staged, issues, CompositionResultStatus.Stale,
                        CompositionIssueCode.StaleOperation, default,
                        "The desired target changed before application.");
                    return result;
                }

                Dictionary<ContentKey, PartDefinition> previousDefinitions =
                    previousParts.ToDictionary(pair => pair.Key, pair => pair.Value.Winner.Definition);
                List<ContentKey> previousOrder = CompositionGraph.TopologicalOrder(previousParts.Keys, previousDefinitions);
                previousOrder.Reverse();

                foreach (ContentKey key in previousOrder)
                {
                    PartRecord previous = previousParts[key];
                    if (previous.IsDetachUncertain)
                    {
                        operation.HasDetachFailure = true;
                        operation.HasUncertainDetachFailure = true;
                        uncertainDetach.Add(key);
                        issues.Add(new CompositionIssue(
                            CompositionIssueCode.DetachFailed,
                            key,
                            "The previous detach may already have applied and will not be replayed."));
                        break;
                    }

                    if (!IsOperationTargetsCurrent(operation, out string targetBeforeDetachIssue))
                    {
                        issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, key,
                            $"An exact external target in the affected key closure became stale before detach. {targetBeforeDetachIssue}"));
                        break;
                    }

                    PartMaterializationContext context = CreateContext(operation, previous.Winner.OwnerId, key);
                    PartEffectResult detachResult;
                    try
                    {
                        detachResult = previous.Winner.Definition.Materializer.Detach(previous.Materialization, context);
                    }
                    catch (Exception exception)
                    {
                        detachResult = PartEffectResult.Failed(exception.Message, true);
                    }

                    if (detachResult == null || !detachResult.Succeeded)
                    {
                        operation.HasDetachFailure = true;
                        bool mayHaveEffects = detachResult == null || detachResult.EffectsMayHaveApplied;
                        if (mayHaveEffects)
                        {
                            operation.HasUncertainDetachFailure = true;
                            uncertainDetach.Add(key);
                            effects.Add(key);
                        }

                        issues.Add(new CompositionIssue(
                            CompositionIssueCode.DetachFailed,
                            key,
                            detachResult == null ? "The materializer returned no detach result." : detachResult.Issue));
                        break;
                    }

                    detached.Add(key);
                    if (detachResult.EffectsMayHaveApplied)
                    {
                        effects.Add(key);
                    }

                    if (!IsOperationTargetsCurrent(operation, out string targetAfterDetachIssue))
                    {
                        issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, key,
                            $"An exact external target in the affected key closure became stale during detach. {targetAfterDetachIssue}"));
                        break;
                    }

                    if (!IsOperationCurrent(operation))
                    {
                        issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, key,
                            "The operation was invalidated during detach."));
                        break;
                    }
                }

                bool detachFailed = issues.Any(issue => issue.Code == CompositionIssueCode.DetachFailed);
                bool staleDuringEffects = issues.Any(issue => issue.Code == CompositionIssueCode.StaleOperation);
                if (!detachFailed && !staleDuringEffects)
                {
                    foreach (ContentKey key in targetOrder)
                    {
                        if (!IsOperationTargetsCurrent(operation, out string targetBeforeApplyIssue))
                        {
                            issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, key,
                                $"An exact external target in the affected key closure became stale before application. {targetBeforeApplyIssue}"));
                            break;
                        }

                        StagedPart candidate = staged[key];
                        PartMaterialization previous = previousParts.TryGetValue(key, out PartRecord record)
                            ? record.Materialization
                            : null;
                        PartEffectResult applyResult;
                        try
                        {
                            applyResult = candidate.Winner.Definition.Materializer.Apply(
                                candidate.Materialization,
                                previous,
                                candidate.Context);
                        }
                        catch (Exception exception)
                        {
                            applyResult = PartEffectResult.Failed(exception.Message, true);
                        }

                        if (applyResult == null || !applyResult.Succeeded)
                        {
                            bool mayHaveEffects = applyResult == null || applyResult.EffectsMayHaveApplied;
                            if (mayHaveEffects)
                            {
                                effects.Add(key);
                                uncertainApply[key] = new PartRecord(candidate.Winner, candidate.Materialization, true);
                                staged.Remove(key);
                            }

                            issues.Add(new CompositionIssue(
                                CompositionIssueCode.ApplyFailed,
                                key,
                                applyResult == null ? "The materializer returned no apply result." : applyResult.Issue));
                            break;
                        }

                        if (applyResult.EffectsMayHaveApplied)
                        {
                            effects.Add(key);
                        }

                        applied[key] = new PartRecord(candidate.Winner, candidate.Materialization, false);
                        staged.Remove(key);
                        if (!IsOperationTargetsCurrent(operation, out string targetAfterApplyIssue))
                        {
                            issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, key,
                                $"An exact external target in the affected key closure became stale during application. {targetAfterApplyIssue}"));
                            break;
                        }

                        if (!IsOperationCurrent(operation))
                        {
                            issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, key,
                                "The operation was invalidated during application."));
                            break;
                        }
                    }
                }

                if (!issues.Any(issue => issue.Code == CompositionIssueCode.StaleOperation) &&
                    !IsOperationTargetsCurrent(operation, out string targetBeforeCommitIssue))
                {
                    issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, default,
                        $"An exact external target became stale before commit. {targetBeforeCommitIssue}"));
                }

                bool applyOrCloseFailure = issues.Any(issue =>
                    issue.Code == CompositionIssueCode.DetachFailed ||
                    issue.Code == CompositionIssueCode.ApplyFailed ||
                    issue.Code == CompositionIssueCode.StaleOperation);
                if (applyOrCloseFailure)
                {
                    ExitApplicationPhase(operation, ref applicationStarted, ref commitGateAcquired);
                    result = await FinishAfterPartialEffectsAsync(
                        operation,
                        previousParts,
                        detached,
                        uncertainDetach,
                        applied,
                        uncertainApply,
                        staged,
                        effects,
                        issues);
                    return result;
                }

                var changed = effects.OrderBy(key => key).ToArray();
                bool committed;
                long committedRevision;
                lock (_sync)
                {
                    committed = IsOperationCurrentLocked(operation);
                    if (committed)
                    {
                        foreach (ContentKey key in operation.ActionKeys)
                        {
                            _parts.Remove(key);
                        }

                        foreach (KeyValuePair<ContentKey, PartRecord> pair in applied)
                        {
                            _parts[pair.Key] = pair.Value;
                        }

                        if (effects.Count > 0)
                        {
                            _revision = checked(_revision + 1);
                            if (changed.Length > 0)
                            {
                                _pendingDeltas.Add(_revision,
                                    new CompositionDelta(_contextId, operation.Id, _revision, changed));
                            }
                        }

                        committedRevision = _revision;
                    }
                    else
                    {
                        committedRevision = _revision;
                    }
                }

                if (!committed)
                {
                    issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, default,
                        "The operation was invalidated at the commit boundary after effects began."));
                    ExitApplicationPhase(operation, ref applicationStarted, ref commitGateAcquired);
                    result = await FinishAfterPartialEffectsAsync(
                        operation, previousParts, detached, uncertainDetach, applied, uncertainApply,
                        staged, effects, issues);
                    return result;
                }

                ExitApplicationPhase(operation, ref applicationStarted, ref commitGateAcquired);
                QueueReleaseRecords(
                    operation,
                    previousParts.Where(pair => detached.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value));

                bool degraded = issues.Count > operation.GraphIssues.Count;
                if (operation.GraphIssues.Count > 0)
                {
                    degraded = true;
                }

                result = Result(
                    degraded ? CompositionResultStatus.Degraded : changed.Length > 0
                        ? CompositionResultStatus.Committed
                        : operation.GraphIssues.Count > 0 ? CompositionResultStatus.Degraded : CompositionResultStatus.NoChange,
                    operation.Id,
                    committedRevision,
                    changed.Length > 0,
                    changed,
                    issues);
            }
            catch (OperationCanceledException)
            {
                result = await FinishBeforeEffectsAsync(
                    operation,
                    staged,
                    issues,
                    IsOperationCurrent(operation) ? CompositionResultStatus.Cancelled : CompositionResultStatus.Stale,
                    CompositionIssueCode.Cancelled,
                    default,
                    "The operation was cancelled while waiting for its key closure.");
            }
            finally
            {
                if (applicationStarted)
                {
                    lock (_sync)
                    {
                        _applicationThreadId = 0;
                        foreach (ContentKey key in operation.ActionKeys)
                        {
                            _applyingKeys.Remove(key);
                        }
                    }
                }

                if (commitGateAcquired)
                {
                    _commitGate.Release();
                }

                for (int i = acquiredGates.Count - 1; i >= 0; i--)
                {
                    acquiredGates[i].Release();
                }

            }

            return result;
        }

        private async Task<CompositionResult> FinishBeforeEffectsAsync(
            Operation operation,
            IDictionary<ContentKey, StagedPart> staged,
            IList<CompositionIssue> issues,
            CompositionResultStatus requestedStatus,
            CompositionIssueCode issueCode,
            ContentKey key,
            string message)
        {
            if (!IsOperationTargetsCurrent(operation, out string targetIssue))
            {
                requestedStatus = CompositionResultStatus.Stale;
                issueCode = CompositionIssueCode.StaleOperation;
                message = string.IsNullOrEmpty(message)
                    ? $"An exact external target became stale before effects. {targetIssue}"
                    : $"{message} An exact external target became stale before effects. {targetIssue}";
            }

            if (issueCode != CompositionIssueCode.None && !string.IsNullOrEmpty(message) &&
                !issues.Any(issue => issue.Code == issueCode && issue.Key == key))
            {
                issues.Add(new CompositionIssue(issueCode, key, message));
            }

            List<CompositionIssue> releaseIssues = await ReleaseStagedAsync(staged);
            foreach (CompositionIssue releaseIssue in releaseIssues)
            {
                issues.Add(releaseIssue);
            }

            CompositionResultStatus status = releaseIssues.Count > 0 ? CompositionResultStatus.Degraded : requestedStatus;
            return Result(status, operation.Id, Revision, false, null, issues);
        }

        private async Task<CompositionResult> FinishAfterPartialEffectsAsync(
            Operation operation,
            IDictionary<ContentKey, PartRecord> previousParts,
            ISet<ContentKey> detached,
            ISet<ContentKey> uncertainDetach,
            IDictionary<ContentKey, PartRecord> applied,
            IDictionary<ContentKey, PartRecord> uncertainApply,
            IDictionary<ContentKey, StagedPart> staged,
            ISet<ContentKey> effects,
            IList<CompositionIssue> issues)
        {
            if (!IsOperationTargetsCurrent(operation, out string targetIssue) &&
                !issues.Any(issue => issue.Code == CompositionIssueCode.StaleOperation))
            {
                issues.Add(new CompositionIssue(CompositionIssueCode.StaleOperation, default,
                    $"An exact external target became stale after effects began. {targetIssue}"));
            }

            long revision;
            var changed = effects.OrderBy(key => key).ToArray();
            lock (_sync)
            {
                foreach (ContentKey key in detached)
                {
                    _parts.Remove(key);
                }

                foreach (ContentKey key in uncertainDetach)
                {
                    if (previousParts.TryGetValue(key, out PartRecord previous))
                    {
                        _parts[key] = previous.WithUncertain(true, true);
                    }
                }

                foreach (KeyValuePair<ContentKey, PartRecord> pair in applied)
                {
                    _parts[pair.Key] = pair.Value.WithUncertain(true);
                }

                foreach (KeyValuePair<ContentKey, PartRecord> pair in uncertainApply)
                {
                    _parts[pair.Key] = pair.Value.WithUncertain(true);
                }

                if (effects.Count > 0)
                {
                    _revision = checked(_revision + 1);
                    if (changed.Length > 0)
                    {
                        _pendingDeltas.Add(_revision,
                            new CompositionDelta(_contextId, operation.Id, _revision, changed));
                    }
                }

                revision = _revision;
            }

            var detachedRecords = new Dictionary<ContentKey, PartRecord>();
            foreach (ContentKey key in detached)
            {
                if (previousParts.TryGetValue(key, out PartRecord record))
                {
                    detachedRecords.Add(key, record);
                }
            }

            QueueReleaseRecords(operation, detachedRecords);
            List<CompositionIssue> releaseIssues = await ReleaseStagedAsync(staged);
            foreach (CompositionIssue releaseIssue in releaseIssues)
            {
                issues.Add(releaseIssue);
            }

            bool hasUncertainEffects = effects.Count > 0 || uncertainDetach.Count > 0 || uncertainApply.Count > 0;
            bool staleBeforeAnyEffect = !hasUncertainEffects &&
                issues.Any(issue => issue.Code == CompositionIssueCode.StaleOperation);
            return Result(
                hasUncertainEffects
                    ? CompositionResultStatus.Degraded
                    : staleBeforeAnyEffect ? CompositionResultStatus.Stale : CompositionResultStatus.Faulted,
                operation.Id,
                revision,
                hasUncertainEffects,
                changed,
                issues);
        }

        private async Task<List<CompositionIssue>> ReleaseStagedAsync(
            IDictionary<ContentKey, StagedPart> staged)
        {
            var issues = new List<CompositionIssue>();
            foreach (KeyValuePair<ContentKey, StagedPart> pair in staged.ToArray())
            {
                var release = new PendingRelease(
                    pair.Key,
                    pair.Value.Winner,
                    pair.Value.Materialization,
                    pair.Value.Context);
                issues.AddRange(await ReleaseAndRetainFailedAsync(release));
            }

            staged.Clear();
            return issues;
        }

        private void QueueReleaseRecords(
            Operation operation,
            IDictionary<ContentKey, PartRecord> records)
        {
            Dictionary<ContentKey, PartDefinition> definitions =
                records.ToDictionary(pair => pair.Key, pair => pair.Value.Winner.Definition);
            List<ContentKey> releaseOrder = CompositionGraph.TopologicalOrder(records.Keys, definitions);
            releaseOrder.Reverse();
            foreach (ContentKey key in releaseOrder)
            {
                PartRecord record = records[key];
                PartMaterializationContext context = CreateContext(operation, record.Winner.OwnerId, key);
                operation.PendingReleases.Add(new PendingRelease(
                    key,
                    record.Winner,
                    record.Materialization,
                    context));
            }
        }

        private async Task<List<CompositionIssue>> ReleasePendingAsync(Operation operation)
        {
            var issues = new List<CompositionIssue>();
            PendingRelease[] pendingReleases = operation.PendingReleases.ToArray();
            for (int index = 0; index < pendingReleases.Length; index++)
            {
                PendingRelease release = pendingReleases[index];
                List<CompositionIssue> releaseIssues = await ReleaseAndRetainFailedAsync(release);
                issues.AddRange(releaseIssues);
                if (!releaseIssues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed))
                {
                    continue;
                }

                lock (_sync)
                {
                    for (int remainingIndex = index + 1; remainingIndex < pendingReleases.Length; remainingIndex++)
                    {
                        PendingRelease deferredRelease = pendingReleases[remainingIndex];
                        if (!_failedReleases.Contains(deferredRelease))
                        {
                            _failedReleases.Add(deferredRelease);
                        }
                    }
                }

                break;
            }

            operation.PendingReleases.Clear();
            return issues;
        }

        private void DeferPendingReleases(Operation operation)
        {
            lock (_sync)
            {
                foreach (PendingRelease release in operation.PendingReleases)
                {
                    if (!_failedReleases.Contains(release))
                    {
                        _failedReleases.Add(release);
                    }
                }
            }

            operation.PendingReleases.Clear();
        }

        private void ExitApplicationPhase(
            Operation operation,
            ref bool applicationStarted,
            ref bool commitGateAcquired)
        {
            if (applicationStarted)
            {
                lock (_sync)
                {
                    _applicationThreadId = 0;
                    foreach (ContentKey key in operation.ActionKeys)
                    {
                        _applyingKeys.Remove(key);
                    }
                }

                applicationStarted = false;
            }

            if (commitGateAcquired)
            {
                _commitGate.Release();
                commitGateAcquired = false;
            }
        }

        private async Task<List<CompositionIssue>> ReleaseOneAsync(
            ContentKey key,
            Winner winner,
            PartMaterialization materialization,
            PartMaterializationContext context)
        {
            var issues = new List<CompositionIssue>();
            PartReleaseResult release;
            ExecutionScope executionScope = EnterExecutionScope();
            try
            {
                release = await winner.Definition.Materializer.ReleaseAsync(
                    materialization,
                    context,
                    CancellationToken.None);
            }
            catch (Exception exception)
            {
                issues.Add(new CompositionIssue(CompositionIssueCode.ReleaseFailed, key, exception.Message));
                return issues;
            }
            finally
            {
                ExitExecutionScope(executionScope);
            }

            if (release == null || release.Outcome == PartReleaseOutcome.Failed)
            {
                issues.Add(new CompositionIssue(CompositionIssueCode.ReleaseFailed, key,
                    release == null ? "The materializer returned no release result." : release.Issue));
            }
            else if (release.Outcome == PartReleaseOutcome.Pending)
            {
                issues.Add(new CompositionIssue(CompositionIssueCode.ReleasePending, key, release.Issue));
            }

            return issues;
        }

        private List<CompositionIssue> PublishDelta(CompositionDelta delta)
        {
            var issues = new List<CompositionIssue>();
            Action<CompositionDelta> handlers = Committed;
            if (handlers == null)
            {
                return issues;
            }

            foreach (Action<CompositionDelta> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(delta);
                }
                catch (Exception exception)
                {
                    issues.Add(new CompositionIssue(CompositionIssueCode.NotificationFailed, default, exception.Message));
                }
            }

            return issues;
        }

        private List<CompositionIssue> DrainPendingDeltas()
        {
            lock (_sync)
            {
                if (_publishingDeltas)
                {
                    return new List<CompositionIssue>();
                }

                _publishingDeltas = true;
            }

            var issues = new List<CompositionIssue>();
            try
            {
                while (true)
                {
                    CompositionDelta delta;
                    lock (_sync)
                    {
                        if (_pendingDeltas.Count == 0)
                        {
                            _publishingDeltas = false;
                            return issues;
                        }

                        KeyValuePair<long, CompositionDelta> next = _pendingDeltas.First();
                        _pendingDeltas.Remove(next.Key);
                        delta = next.Value;
                    }

                    issues.AddRange(PublishDelta(delta));
                }
            }
            catch
            {
                lock (_sync)
                {
                    _publishingDeltas = false;
                }

                throw;
            }
        }

        private PartMaterializationContext CreateContext(Operation operation, CompositionOwnerId ownerId, ContentKey key)
        {
            return new PartMaterializationContext(
                _contextId,
                operation.Id,
                ownerId.IsValid ? ownerId : operation.InitiatingOwnerId,
                key,
                Revision,
                operation.CloseContext,
                operation.LockKeys.OrderBy(item => item).ToArray());
        }

        private List<ContentKey> TopologicalTargetOrder(Operation operation)
        {
            var selected = operation.Targets.Keys.Where(operation.ActionKeys.Contains).ToArray();
            var definitions = operation.Targets.ToDictionary(pair => pair.Key, pair => pair.Value.Definition);
            return CompositionGraph.TopologicalOrder(selected, definitions);
        }

        private SemaphoreSlim GetKeyGate(ContentKey key)
        {
            lock (_sync)
            {
                if (!_keyGates.TryGetValue(key, out SemaphoreSlim gate))
                {
                    gate = new SemaphoreSlim(1, 1);
                    _keyGates.Add(key, gate);
                }

                return gate;
            }
        }

        private void ReleaseOperationKeyReferencesLocked(Operation operation)
        {
            foreach (ContentKey key in operation.LockKeys)
            {
                if (!_keyOperationReferences.TryGetValue(key, out int referenceCount) || referenceCount <= 1)
                {
                    _keyOperationReferences.Remove(key);
                    _latestOperationByKey.Remove(key);
                    _keyGates.Remove(key);
                }
                else
                {
                    _keyOperationReferences[key] = referenceCount - 1;
                }
            }
        }

        private List<PendingRelease> TakeFailedReleasesLocked(CompositionOwnerId? ownerId)
        {
            var releases = new List<PendingRelease>();
            for (int i = _failedReleases.Count - 1; i >= 0; i--)
            {
                PendingRelease release = _failedReleases[i];
                if (!ownerId.HasValue || release.Context.ContributionOwnerId == ownerId.Value)
                {
                    releases.Add(release);
                    _failedReleases.RemoveAt(i);
                }
            }

            releases.Reverse();
            return releases;
        }

        private async Task<List<CompositionIssue>> RetryFailedReleasesAsync(CompositionOwnerId? ownerId)
        {
            List<PendingRelease> releases;
            lock (_sync)
            {
                releases = TakeFailedReleasesLocked(ownerId);
            }

            return await RetryReleaseHandlesAsync(releases);
        }

        private async Task<List<CompositionIssue>> RetryReleaseHandlesAsync(
            IEnumerable<PendingRelease> releases)
        {
            var issues = new List<CompositionIssue>();
            PendingRelease[] pendingReleases = releases.ToArray();
            for (int index = 0; index < pendingReleases.Length; index++)
            {
                List<CompositionIssue> releaseIssues =
                    await ReleaseAndRetainFailedAsync(pendingReleases[index]);
                issues.AddRange(releaseIssues);
                if (!releaseIssues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed))
                {
                    continue;
                }

                lock (_sync)
                {
                    for (int remainingIndex = index + 1; remainingIndex < pendingReleases.Length; remainingIndex++)
                    {
                        PendingRelease deferredRelease = pendingReleases[remainingIndex];
                        if (!_failedReleases.Contains(deferredRelease))
                        {
                            _failedReleases.Add(deferredRelease);
                        }
                    }
                }

                break;
            }

            return issues;
        }

        private async Task<List<CompositionIssue>> ReleaseAndRetainFailedAsync(PendingRelease release)
        {
            List<CompositionIssue> issues = await ReleaseOneAsync(
                release.Key, release.Winner, release.Materialization, release.Context);
            if (issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed))
            {
                lock (_sync)
                {
                    if (!_failedReleases.Contains(release))
                    {
                        _failedReleases.Add(release);
                    }
                }
            }

            return issues;
        }

        private bool IsOperationCurrent(Operation operation)
        {
            lock (_sync)
            {
                return IsOperationCurrentLocked(operation);
            }
        }

        private static bool IsExternalTargetCurrent(
            Func<bool> isTargetCurrent,
            out string issue)
        {
            issue = string.Empty;
            if (isTargetCurrent == null)
            {
                return true;
            }

            try
            {
                bool isCurrent = isTargetCurrent();
                if (!isCurrent)
                {
                    issue = "The target guard returned false.";
                }

                return isCurrent;
            }
            catch (Exception exception)
            {
                issue = $"The target guard threw {exception.GetType().Name}: {exception.Message}";
                return false;
            }
        }

        private bool IsOperationTargetsCurrent(Operation operation, out string issue)
        {
            issue = string.Empty;
            if (operation == null)
            {
                return true;
            }

            var staleOwners = new List<ContributionState>();
            bool allCurrent = true;
            if (!IsExternalTargetCurrent(operation.IsTargetCurrent, out string initiatingIssue))
            {
                allCurrent = false;
                ContributionState initiatingOwner = FindContributionState(operation.InitiatingOwnerId);
                if (initiatingOwner != null)
                {
                    staleOwners.Add(initiatingOwner);
                }

                issue = $"The initiating contribution target is stale. {initiatingIssue}";
            }

            foreach (ContributionState guardedTarget in operation.GuardedTargets)
            {
                if (IsExternalTargetCurrent(guardedTarget.IsTargetCurrent, out string targetIssue))
                {
                    continue;
                }

                allCurrent = false;
                staleOwners.Add(guardedTarget);
                if (string.IsNullOrEmpty(issue))
                {
                    issue = $"A guarded contribution used by the target dependency closure is stale. {targetIssue}";
                }
            }

            if (allCurrent)
            {
                return true;
            }

            foreach (ContributionState staleOwner in staleOwners.Distinct())
            {
                InvalidateContributionTarget(staleOwner);
            }

            return false;
        }

        private ContributionState FindContributionState(CompositionOwnerId ownerId)
        {
            lock (_sync)
            {
                return _owners.TryGetValue(ownerId, out ContributionState owner)
                    ? owner
                    : null;
            }
        }

        private bool IsOperationCurrentLocked(Operation operation)
        {
            if ((_closed || _closing) && !operation.CloseContext)
            {
                return false;
            }

            foreach (ContentKey key in operation.LockKeys)
            {
                if (!_latestOperationByKey.TryGetValue(key, out CompositionOperationId current) || current != operation.Id)
                {
                    return false;
                }
            }

            return true;
        }

        private bool PartMatches(IDictionary<ContentKey, PartRecord> parts, ContentKey key, Winner winner)
        {
            return parts.TryGetValue(key, out PartRecord part) &&
                   !part.IsUncertain &&
                   part.Winner.OwnerId == winner.OwnerId &&
                   ReferenceEquals(part.Winner.Definition, winner.Definition);
        }

        private static Dictionary<ContentKey, Winner> ResolveWinners(
            IReadOnlyDictionary<CompositionOwnerId, ContributionState> owners,
            out List<CompositionIssue> issues)
        {
            var candidates = new Dictionary<ContentKey, List<Winner>>();
            foreach (ContributionState owner in owners.Values)
            {
                if (owner.IsClosed || owner.IsTargetInvalidated)
                {
                    continue;
                }

                foreach (KeyValuePair<ContentKey, PartDefinition> pair in owner.Entries)
                {
                    if (!candidates.TryGetValue(pair.Key, out List<Winner> list))
                    {
                        list = new List<Winner>();
                        candidates.Add(pair.Key, list);
                    }

                    list.Add(new Winner(owner.Handle.OwnerId, owner.Handle.Priority, pair.Value));
                }
            }

            var winners = new Dictionary<ContentKey, Winner>();
            issues = new List<CompositionIssue>();
            foreach (KeyValuePair<ContentKey, List<Winner>> pair in candidates.OrderBy(item => item.Key))
            {
                int highestPriority = pair.Value.Max(candidate => candidate.Priority);
                Winner winner = null;
                int highestCount = 0;
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    if (pair.Value[i].Priority == highestPriority)
                    {
                        highestCount++;
                        winner = pair.Value[i];
                    }
                }

                if (highestCount > 1)
                {
                    issues.Add(new CompositionIssue(
                        CompositionIssueCode.EqualPriorityConflict,
                        pair.Key,
                        "Multiple owners contribute this key at the highest priority."));
                    continue;
                }

                winners.Add(pair.Key, winner);
            }

            return winners;
        }

        private static Dictionary<ContentKey, PartDefinition> DefinitionsFromWinners(
            IReadOnlyDictionary<ContentKey, Winner> winners)
        {
            return winners.ToDictionary(pair => pair.Key, pair => pair.Value.Definition);
        }

        private static Dictionary<ContentKey, PartDefinition> DefinitionsFromParts(
            IReadOnlyDictionary<ContentKey, PartRecord> parts)
        {
            return parts.ToDictionary(pair => pair.Key, pair => pair.Value.Winner.Definition);
        }

        private static void MergeDefinitions(
            IDictionary<ContentKey, PartDefinition> destination,
            IReadOnlyDictionary<ContentKey, PartDefinition> source)
        {
            foreach (KeyValuePair<ContentKey, PartDefinition> pair in source)
            {
                if (!destination.ContainsKey(pair.Key))
                {
                    destination.Add(pair.Key, pair.Value);
                }
            }
        }

        private static HashSet<ContentKey> GetWinnerChanges(
            IReadOnlyDictionary<ContentKey, Winner> previous,
            IReadOnlyDictionary<ContentKey, Winner> current)
        {
            var changed = new HashSet<ContentKey>(previous.Keys);
            changed.UnionWith(current.Keys);
            changed.RemoveWhere(key => WinnersEqual(
                previous.TryGetValue(key, out Winner oldWinner) ? oldWinner : null,
                current.TryGetValue(key, out Winner newWinner) ? newWinner : null));
            return changed;
        }

        private static bool WinnersEqual(Winner left, Winner right)
        {
            return left == null
                ? right == null
                : right != null && left.OwnerId == right.OwnerId && left.Priority == right.Priority &&
                  ReferenceEquals(left.Definition, right.Definition);
        }

        private static void RestoreEntries(
            ContributionState owner,
            IReadOnlyDictionary<ContentKey, PartDefinition> previous,
            ISet<ContentKey> absent)
        {
            foreach (KeyValuePair<ContentKey, PartDefinition> pair in previous)
            {
                owner.Entries[pair.Key] = pair.Value;
            }

            foreach (ContentKey key in absent)
            {
                owner.Entries.Remove(key);
            }
        }

        private static List<CompositionIssue> FilterIssues(
            IEnumerable<CompositionIssue> issues,
            ISet<ContentKey> keys)
        {
            return issues.Where(issue => !issue.Key.IsValid || keys.Contains(issue.Key)).ToList();
        }

        private static List<CompositionIssue> AddIssue(
            IList<CompositionIssue> issues,
            CompositionIssueCode code,
            ContentKey key,
            string message)
        {
            issues.Add(new CompositionIssue(code, key, message));
            return issues.ToList();
        }

        private CompositionResult Immediate(
            CompositionResultStatus status,
            CompositionIssueCode code,
            ContentKey key,
            string message)
        {
            return Result(status, default, Revision, false, null,
                new[] { new CompositionIssue(code, key, message) });
        }

        private CompositionResult Result(
            CompositionResultStatus status,
            CompositionOperationId operationId,
            long revision,
            bool effectsMayHaveApplied,
            IEnumerable<ContentKey> changedKeys,
            IEnumerable<CompositionIssue> issues)
        {
            return new CompositionResult(status, _contextId, operationId, revision,
                effectsMayHaveApplied, changedKeys, issues);
        }

        private static List<CompositionIssue> CancelOperations(IEnumerable<CancellationTokenSource> cancellations)
        {
            var issues = new List<CompositionIssue>();
            foreach (CancellationTokenSource cancellation in cancellations)
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // A completed operation already relinquished its cancellation source.
                }
                catch (AggregateException exception)
                {
                    issues.Add(new CompositionIssue(
                        CompositionIssueCode.CancellationCallbackFailed,
                        default,
                        exception.Flatten().Message));
                }
            }

            return issues;
        }

        private sealed class ExecutionScope
        {
            private int _isActive = 1;

            public readonly CompositionComposer Composer;
            public readonly ExecutionScope Parent;
            public readonly Operation Operation;
            public bool IsActive => Volatile.Read(ref _isActive) != 0;

            public ExecutionScope(CompositionComposer composer, ExecutionScope parent, Operation operation)
            {
                Composer = composer;
                Parent = parent;
                Operation = operation;
            }

            public void Deactivate()
            {
                Interlocked.Exchange(ref _isActive, 0);
            }
        }

        private sealed class ContributionState
        {
            public readonly CompositionContribution Handle;
            public readonly Dictionary<ContentKey, PartDefinition> Entries = new Dictionary<ContentKey, PartDefinition>();
            public bool IsClosed;
            public bool IsTargetInvalidated;
            public Func<bool> IsTargetCurrent;

            public ContributionState(CompositionContribution handle)
            {
                Handle = handle;
            }
        }

        private sealed class Winner
        {
            public readonly CompositionOwnerId OwnerId;
            public readonly int Priority;
            public readonly PartDefinition Definition;

            public Winner(CompositionOwnerId ownerId, int priority, PartDefinition definition)
            {
                OwnerId = ownerId;
                Priority = priority;
                Definition = definition;
            }
        }

        private sealed class PartRecord
        {
            public readonly Winner Winner;
            public readonly PartMaterialization Materialization;
            public readonly bool IsUncertain;
            public readonly bool IsDetachUncertain;

            public PartRecord(
                Winner winner,
                PartMaterialization materialization,
                bool isUncertain,
                bool isDetachUncertain = false)
            {
                Winner = winner;
                Materialization = materialization;
                IsUncertain = isUncertain;
                IsDetachUncertain = isDetachUncertain;
            }

            public PartRecord WithUncertain(bool uncertain, bool detachUncertain = false) =>
                new PartRecord(Winner, Materialization, uncertain, IsDetachUncertain || detachUncertain);
        }

        private sealed class StagedPart
        {
            public readonly Winner Winner;
            public readonly PartMaterialization Materialization;
            public readonly PartMaterializationContext Context;

            public StagedPart(Winner winner, PartMaterialization materialization, PartMaterializationContext context)
            {
                Winner = winner;
                Materialization = materialization;
                Context = context;
            }
        }

        private sealed class PendingRelease
        {
            public readonly ContentKey Key;
            public readonly Winner Winner;
            public readonly PartMaterialization Materialization;
            public readonly PartMaterializationContext Context;

            public PendingRelease(
                ContentKey key,
                Winner winner,
                PartMaterialization materialization,
                PartMaterializationContext context)
            {
                Key = key;
                Winner = winner;
                Materialization = materialization;
                Context = context;
            }
        }

        private sealed class Operation
        {
            public readonly CompositionOperationId Id;
            public readonly TaskCompletionSource<CompositionResult> Completion =
                new TaskCompletionSource<CompositionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly CompositionOwnerId InitiatingOwnerId;
            public readonly HashSet<ContentKey> ActionKeys;
            public readonly HashSet<ContentKey> LockKeys;
            public readonly Dictionary<ContentKey, Winner> Targets;
            public readonly List<CompositionIssue> GraphIssues;
            public readonly bool CloseContext;
            public readonly Func<bool> IsTargetCurrent;
            public readonly List<ContributionState> GuardedTargets;
            public readonly HashSet<CompositionOwnerId> OwnerIds;
            public bool HasDetachFailure;
            public bool HasUncertainDetachFailure;
            public readonly CancellationTokenSource Cancellation;
            public CancellationToken Token => Cancellation.Token;
            public readonly List<CompositionIssue> CancellationIssues = new List<CompositionIssue>();
            public readonly List<PendingRelease> PendingReleases = new List<PendingRelease>();
            public readonly List<PendingRelease> RetryReleases = new List<PendingRelease>();
            public readonly List<Operation> OperationsToDrainBeforeRelease = new List<Operation>();
            public bool DeferPendingReleases;

            public Operation(
                CompositionOperationId id,
                CompositionOwnerId initiatingOwnerId,
                HashSet<ContentKey> actionKeys,
                HashSet<ContentKey> lockKeys,
                Dictionary<ContentKey, Winner> targets,
                List<CompositionIssue> graphIssues,
                bool closeContext,
                Func<bool> isTargetCurrent,
                List<ContributionState> guardedTargets,
                HashSet<CompositionOwnerId> ownerIds,
                CancellationTokenSource cancellation,
                IReadOnlyList<PendingRelease> retryReleases)
            {
                Id = id;
                InitiatingOwnerId = initiatingOwnerId;
                ActionKeys = actionKeys;
                LockKeys = lockKeys;
                Targets = targets;
                GraphIssues = graphIssues;
                CloseContext = closeContext;
                IsTargetCurrent = isTargetCurrent;
                GuardedTargets = guardedTargets;
                OwnerIds = ownerIds;
                Cancellation = cancellation;
                if (retryReleases != null)
                {
                    RetryReleases.AddRange(retryReleases);
                }
            }
        }
    }
}
