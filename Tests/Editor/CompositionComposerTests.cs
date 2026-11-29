using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Immersive.Composition;
using NUnit.Framework;

namespace Immersive.Composition.Tests
{
    public sealed class CompositionComposerTests
    {
        [Test]
        public async Task HigherPriorityContributionWinsAndClosingItRestoresTheLowerPriorityPart()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            ContentKey key = ContentKey.Create("visual");
            CompositionContribution baseOwner = composer.CreateContribution(
                CompositionOwnerId.Create("profile.base"), 10);
            CompositionContribution temporaryOwner = composer.CreateContribution(
                CompositionOwnerId.Create("activity.override"), 20);

            CompositionResult baseResult = await baseOwner.SetPartAsync(Definition(key, "base", materializer));
            CompositionResult overrideResult = await temporaryOwner.SetPartAsync(
                Definition(key, "override", materializer));

            Assert.That(baseResult.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(overrideResult.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active[key], Is.EqualTo("override"));

            CompositionResult closeResult = await temporaryOwner.CloseAsync();

            Assert.That(closeResult.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active[key], Is.EqualTo("base"));
        }

        [Test]
        public async Task EqualPriorityConflictIsRejectedBeforeMaterializerEffects()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            ContentKey key = ContentKey.Create("visual");
            CompositionContribution first = composer.CreateContribution(
                CompositionOwnerId.Create("owner.first"), 5);
            CompositionContribution second = composer.CreateContribution(
                CompositionOwnerId.Create("owner.second"), 5);

            await first.SetPartAsync(Definition(key, "first", materializer));
            int preparesBeforeConflict = materializer.PrepareCalls;
            int appliesBeforeConflict = materializer.ApplyCalls;

            CompositionResult result = await second.SetPartAsync(Definition(key, "second", materializer));

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(result.Issues.Any(issue => issue.Code == CompositionIssueCode.EqualPriorityConflict), Is.True);
            Assert.That(materializer.PrepareCalls, Is.EqualTo(preparesBeforeConflict));
            Assert.That(materializer.ApplyCalls, Is.EqualTo(appliesBeforeConflict));
            Assert.That(materializer.Active[key], Is.EqualTo("first"));
        }

        [Test]
        public async Task MissingDependencyAndCycleAreRejectedBeforeMaterialization()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.graph"), 1);
            ContentKey a = ContentKey.Create("part.a");
            ContentKey b = ContentKey.Create("part.b");

            CompositionResult missing = await owner.SetPartAsync(
                Definition(a, "a", materializer, b));
            CompositionResult cycle = await owner.SetPartsAsync(new[]
            {
                Definition(a, "a", materializer, b),
                Definition(b, "b", materializer, a)
            });

            Assert.That(missing.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(missing.Issues.Any(issue => issue.Code == CompositionIssueCode.MissingDependency), Is.True);
            Assert.That(cycle.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(cycle.Issues.Any(issue => issue.Code == CompositionIssueCode.DependencyCycle), Is.True);
            Assert.That(materializer.PrepareCalls, Is.Zero);
            Assert.That(materializer.ApplyCalls, Is.Zero);
        }

        [Test]
        public async Task DependencyClosureAppliesPrerequisitesFirstAndAdvancesOneRevision()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.graph"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.palette");
            ContentKey dependentKey = ContentKey.Create("visual.actor");

            CompositionResult initial = await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "visual.v1", materializer, dependencyKey),
                Definition(dependencyKey, "palette.v1", materializer)
            });
            Assert.That(initial.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(initial.Revision, Is.EqualTo(1));

            materializer.Events.Clear();
            CompositionResult update = await owner.SetPartAsync(
                Definition(dependencyKey, "palette.v2", materializer));

            Assert.That(update.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(update.Revision, Is.EqualTo(2));
            Assert.That(materializer.Events, Is.EqualTo(new[]
            {
                "prepare:data.palette",
                "prepare:visual.actor",
                "detach:visual.actor",
                "detach:data.palette",
                "apply:data.palette",
                "apply:visual.actor",
                "release:visual.actor",
                "release:data.palette"
            }));
        }

        [Test]
        public async Task SlowPreparationForOneKeyDoesNotBlockAnUnrelatedKey()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedDescriptor = "slow" };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.concurrent"), 1);
            Task<CompositionResult> slow = owner.SetPartAsync(
                Definition(ContentKey.Create("data.slow"), "slow", materializer));
            await materializer.BlockedPreparationStarted.Task;

            Task<CompositionResult> fast = owner.SetPartAsync(
                Definition(ContentKey.Create("data.fast"), "fast", materializer));
            Task completed = await Task.WhenAny(fast, Task.Delay(TimeSpan.FromSeconds(2)));

            Assert.That(completed, Is.SameAs(fast), "An unrelated key must prepare and commit while the first provider is pending.");
            Assert.That((await fast).Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(slow.IsCompleted, Is.False);

            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);
            Assert.That((await slow).Status, Is.EqualTo(CompositionResultStatus.Committed));
        }

        [Test]
        public async Task SlowReleaseDoesNotBlockUnrelatedCommitOrReverseDeltaOrder()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedReleaseValue = "old" };
            var fastMaterializer = new RecordingMaterializer();
            var revisions = new List<long>();
            composer.Committed += delta => revisions.Add(delta.Revision);
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.release-concurrency"), 1);
            ContentKey slowKey = ContentKey.Create("data.slow-release");
            ContentKey fastKey = ContentKey.Create("data.fast-commit");

            await owner.SetPartAsync(Definition(slowKey, "old", materializer));
            Task<CompositionResult> slowUpdate = owner.SetPartAsync(
                Definition(slowKey, "new", materializer));
            await materializer.BlockedReleaseStarted.Task;

            Task<CompositionResult> fastUpdate = owner.SetPartAsync(
                Definition(fastKey, "fast", fastMaterializer));
            Task completed = await Task.WhenAny(fastUpdate, Task.Delay(TimeSpan.FromSeconds(2)));

            Assert.That(completed, Is.SameAs(fastUpdate), "Cleanup for one key must not hold the global commit boundary.");
            Assert.That((await fastUpdate).Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(slowUpdate.IsCompleted, Is.False);
            Assert.That(revisions, Is.EqualTo(new long[] { 1, 2, 3 }));

            materializer.CompleteBlockedRelease();
            Assert.That((await slowUpdate).Status, Is.EqualTo(CompositionResultStatus.Committed));
        }

        [Test]
        public async Task NewerOperationInvalidatesLatePreparationAndReleasesItsAcquisition()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedDescriptor = "old" };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.operation"), 1);
            ContentKey key = ContentKey.Create("visual");

            Task<CompositionResult> oldOperation = owner.SetPartAsync(Definition(key, "old", materializer));
            await materializer.BlockedPreparationStarted.Task;
            Task<CompositionResult> currentOperation = owner.SetPartAsync(Definition(key, "current", materializer));
            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);

            CompositionResult stale = await oldOperation;
            CompositionResult committed = await currentOperation;

            Assert.That(stale.Status, Is.EqualTo(CompositionResultStatus.Stale));
            Assert.That(committed.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.DestroyedValues, Does.Contain("old"));
            Assert.That(materializer.Active[key], Is.EqualTo("current"));
        }

        [Test]
        public async Task ExternalTargetChangeDuringPreparationRejectsBeforeMaterializerEffects()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedDescriptor = "late-target" };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.external-target"), 1);
            ContentKey key = ContentKey.Create("visual");
            bool isTargetCurrent = true;

            Task<CompositionResult> update = owner.SetPartWhileCurrentAsync(
                Definition(key, "late-target", materializer),
                () => isTargetCurrent);
            await materializer.BlockedPreparationStarted.Task;
            isTargetCurrent = false;
            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);

            CompositionResult result = await update;

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Stale));
            Assert.That(result.EffectsMayHaveApplied, Is.False);
            Assert.That(result.Revision, Is.Zero);
            Assert.That(materializer.ApplyCalls, Is.Zero);
            Assert.That(materializer.DestroyedValues, Does.Contain("late-target"));
            Assert.That(materializer.Active, Is.Empty);
            Assert.That((await composer.CloseAsync()).Status,
                Is.EqualTo(CompositionResultStatus.NoChange));
        }

        [Test]
        public async Task StaleGuardedIntentCannotWinALaterOwnerCommit()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedDescriptor = "stale-target" };
            CompositionContribution staleOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.stale-target"), 20);
            CompositionContribution currentOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.current-target"), 10);
            ContentKey key = ContentKey.Create("visual");
            bool isTargetCurrent = true;

            Task<CompositionResult> staleUpdate = staleOwner.SetPartWhileCurrentAsync(
                Definition(key, "stale-target", materializer),
                () => isTargetCurrent);
            await materializer.BlockedPreparationStarted.Task;
            isTargetCurrent = false;

            Task<CompositionResult> currentUpdate = currentOwner.SetPartAsync(
                Definition(key, "current-target", materializer));
            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);

            CompositionResult staleResult = await staleUpdate;
            CompositionResult currentResult = await currentUpdate;

            Assert.That(staleResult.Status, Is.EqualTo(CompositionResultStatus.Stale));
            Assert.That(materializer.DestroyedValues, Does.Contain("stale-target"));
            Assert.That(currentResult.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active[key], Is.EqualTo("current-target"),
                "A later owner must not materialize intent rejected by the stale target guard.");
            Assert.That(materializer.ApplyCalls, Is.EqualTo(1));
        }

        [Test]
        public async Task GuardedOwnerRejectsUnguardedMutationAfterItsTargetBecomesStale()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            CompositionContribution guardedOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.expired-target"), 20);
            CompositionContribution currentOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.live-target"), 10);
            ContentKey key = ContentKey.Create("visual");
            bool isTargetCurrent = true;

            CompositionResult initial = await guardedOwner.SetPartWhileCurrentAsync(
                Definition(key, "old-guarded-content", materializer),
                () => isTargetCurrent);
            Assert.That(initial.Status, Is.EqualTo(CompositionResultStatus.Committed));

            isTargetCurrent = false;
            CompositionResult staleAttempt = await guardedOwner.SetPartAsync(
                Definition(key, "never-accepted-content", materializer),
                CancellationToken.None);
            CompositionResult replacement = await currentOwner.SetPartAsync(
                Definition(key, "live-content", materializer));

            Assert.That(staleAttempt.Status, Is.EqualTo(CompositionResultStatus.Stale));
            Assert.That(replacement.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active[key], Is.EqualTo("live-content"),
                "Once its target is stale, a guarded owner's earlier intent must not retain precedence.");
        }

        [Test]
        public async Task StaleGuardedWinnerIsInvalidatedWhenAnotherOwnersDependencyUpdateIsPreparing()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            CompositionContribution paletteOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.palette"), 10);
            CompositionContribution visualOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.guarded-visual"), 20);
            ContentKey paletteKey = ContentKey.Create("data.palette");
            ContentKey visualKey = ContentKey.Create("visual.actor");
            bool isVisualTargetCurrent = true;

            CompositionResult initialPalette = await paletteOwner.SetPartAsync(
                Definition(paletteKey, "palette.v1", materializer));
            CompositionResult initialVisual = await visualOwner.SetPartWhileCurrentAsync(
                Definition(visualKey, "visual.v1", materializer, paletteKey),
                () => isVisualTargetCurrent);

            Assert.That(initialPalette.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(initialVisual.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active[paletteKey], Is.EqualTo("palette.v1"));
            Assert.That(materializer.Active[visualKey], Is.EqualTo("visual.v1"));
            int applyCallsBeforeUpdate = materializer.ApplyCalls;
            materializer.BlockedDescriptor = "palette.v2";

            Task<CompositionResult> update = paletteOwner.SetPartAsync(
                Definition(paletteKey, "palette.v2", materializer));
            await materializer.BlockedPreparationStarted.Task;
            isVisualTargetCurrent = false;
            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);

            CompositionResult result = await update;

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Stale));
            Assert.That(result.EffectsMayHaveApplied, Is.False);
            Assert.That(result.Revision, Is.EqualTo(2));
            Assert.That(materializer.ApplyCalls, Is.EqualTo(applyCallsBeforeUpdate));
            Assert.That(materializer.DestroyedValues, Does.Contain("palette.v2"));
            Assert.That(materializer.Active[paletteKey], Is.EqualTo("palette.v1"));
            Assert.That(materializer.Active[visualKey], Is.EqualTo("visual.v1"));
            await composer.CloseAsync();
        }

        [Test]
        public async Task CallerCancellationDuringPreparationReleasesLateAcquisitionWithoutApplying()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedDescriptor = "cancelled-late" };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.cancelled-preparation"), 1);
            ContentKey key = ContentKey.Create("visual");
            using var cancellation = new CancellationTokenSource();

            Task<CompositionResult> preparation = owner.SetPartAsync(
                Definition(key, "cancelled-late", materializer),
                cancellation.Token);
            await materializer.BlockedPreparationStarted.Task;
            cancellation.Cancel();
            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);

            CompositionResult result = await preparation;

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Cancelled));
            Assert.That(result.EffectsMayHaveApplied, Is.False);
            Assert.That(result.Revision, Is.Zero);
            Assert.That(materializer.ApplyCalls, Is.Zero);
            Assert.That(materializer.DestroyedValues, Does.Contain("cancelled-late"));
            Assert.That(materializer.Active, Is.Empty);
        }

        [Test]
        public async Task OwnerCloseInvalidatesPendingPreparationAndDoesNotPublishLateContent()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedDescriptor = "late" };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.closing"), 1);
            ContentKey key = ContentKey.Create("visual");

            Task<CompositionResult> preparation = owner.SetPartAsync(Definition(key, "late", materializer));
            await materializer.BlockedPreparationStarted.Task;
            Task<CompositionResult> closing = owner.CloseAsync();
            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);

            CompositionResult stale = await preparation;
            CompositionResult closeResult = await closing;

            Assert.That(stale.Status, Is.EqualTo(CompositionResultStatus.Stale));
            Assert.That(closeResult.Status, Is.EqualTo(CompositionResultStatus.NoChange));
            Assert.That(materializer.ApplyCalls, Is.Zero);
            Assert.That(materializer.DestroyedValues, Does.Contain("late"));
        }

        [Test]
        public async Task PreCancelledContextCloseDoesNotCloseContext()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            CompositionResult close = await composer.CloseAsync(cancellation.Token);
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.after-cancelled-close"), 1);
            CompositionResult set = await owner.SetPartAsync(
                Definition(ContentKey.Create("visual.after-cancel"), "visible", materializer));

            Assert.That(close.Status, Is.EqualTo(CompositionResultStatus.Cancelled));
            Assert.That(set.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active.Count, Is.EqualTo(1));

            await composer.CloseAsync();
        }

        [Test]
        public async Task CancellingOneContextCloseWaiterDoesNotCancelSharedCleanup()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { BlockedReleaseValue = "old" };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.shared-close"), 1);
            ContentKey key = ContentKey.Create("visual.shared-close");
            await owner.SetPartAsync(Definition(key, "old", materializer));

            Task<CompositionResult> update = owner.SetPartAsync(Definition(key, "new", materializer));
            await materializer.BlockedReleaseStarted.Task;

            using var cancellation = new CancellationTokenSource();
            Task<CompositionResult> cancelledWait = composer.CloseAsync(cancellation.Token);
            cancellation.Cancel();
            CompositionResult callerResult = await cancelledWait;

            Assert.That(callerResult.Status, Is.EqualTo(CompositionResultStatus.Cancelled));
            Assert.That(materializer.DestroyedValues, Does.Not.Contain("old"));

            Task<CompositionResult> sharedClose = composer.CloseAsync();
            Assert.That(sharedClose.IsCompleted, Is.False,
                "A later caller must join the close attempt and wait for the active release.");

            materializer.CompleteBlockedRelease();
            await update;
            CompositionResult closeResult = await sharedClose;

            Assert.That(closeResult.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active, Is.Empty);
            Assert.That(materializer.DestroyedValues, Does.Contain("old"));
            Assert.That(materializer.DestroyedValues, Does.Contain("new"));
        }

        [Test]
        public async Task ContextCloseWaitsForActiveReleaseAndCarriesItsIssues()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                BlockedReleaseValue = "old",
                BlockedReleaseOutcome = PartReleaseOutcome.Pending,
                BlockedReleaseIssue = "The old resource is still being destroyed."
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.close-release-barrier"), 1);
            ContentKey key = ContentKey.Create("visual.release-barrier");
            await owner.SetPartAsync(Definition(key, "old", materializer));

            Task<CompositionResult> update = owner.SetPartAsync(Definition(key, "new", materializer));
            await materializer.BlockedReleaseStarted.Task;
            Task<CompositionResult> close = composer.CloseAsync();

            Assert.That(close.IsCompleted, Is.False,
                "Context close must drain the complete operation task, including ReleaseAsync.");

            materializer.CompleteBlockedRelease();
            await update;
            CompositionResult closeResult = await close;

            Assert.That(closeResult.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(closeResult.Issues.Any(issue =>
                issue.Code == CompositionIssueCode.ReleasePending &&
                issue.Message == "The old resource is still being destroyed."), Is.True);
            Assert.That(materializer.Active, Is.Empty);
        }

        [Test]
        public async Task PreCancelledOwnerCloseFromReleaseCallbackRemainsCancelled()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                CallbackReleaseValue = "old"
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.close-cancelled-reentrant-release"), 1);
            ContentKey key = ContentKey.Create("visual.close-cancelled-reentrant-release");
            CompositionResult reentrantResult = null;
            materializer.ReleaseCallback = async () =>
            {
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                reentrantResult = await owner.CloseAsync(cancellation.Token);
            };
            await owner.SetPartAsync(Definition(key, "old", materializer));

            CompositionResult result = await owner.SetPartAsync(Definition(key, "current", materializer));

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(reentrantResult, Is.Not.Null);
            Assert.That(reentrantResult.Status, Is.EqualTo(CompositionResultStatus.Cancelled));
            Assert.That(reentrantResult.Issues.Any(issue => issue.Code == CompositionIssueCode.Cancelled), Is.True);
            await composer.CloseAsync();
        }
        [Test]
        public async Task OwnerCloseFromItsReleaseCallbackIsRejectedBeforeWaitingForCloseGate()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                CallbackReleaseValue = "old"
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.close-reentrant-release"), 1);
            ContentKey key = ContentKey.Create("visual.close-reentrant-release");
            CompositionResult reentrantResult = null;
            materializer.ReleaseCallback = async () =>
            {
                Task<CompositionResult> reentrant = owner.CloseAsync();
                await Task.WhenAny(reentrant, Task.Delay(TimeSpan.FromMilliseconds(100)));
                if (reentrant.IsCompleted)
                {
                    reentrantResult = await reentrant;
                }
            };
            await owner.SetPartAsync(Definition(key, "old", materializer));

            CompositionResult result = await owner.CloseAsync();

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(reentrantResult, Is.Not.Null);
            Assert.That(reentrantResult.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(reentrantResult.Issues.Any(issue => issue.Code == CompositionIssueCode.ReentrantMutation), Is.True);
            Assert.That(materializer.Active, Is.Empty);
        }
        [Test]
        public async Task OverlappingMutationFromReleaseCallbackIsRejectedInsteadOfDeadlocking()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                CallbackReleaseValue = "old"
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.release-reentrant-mutation"), 1);
            ContentKey key = ContentKey.Create("visual.release-reentrant-mutation");
            CompositionResult reentrantResult = null;
            materializer.ReleaseCallback = async () =>
            {
                Task<CompositionResult> reentrant = owner.SetPartAsync(
                    Definition(key, "from-release-callback", materializer));
                await Task.WhenAny(reentrant, Task.Delay(TimeSpan.FromMilliseconds(100)));
                if (reentrant.IsCompleted)
                {
                    reentrantResult = await reentrant;
                }
            };
            await owner.SetPartAsync(Definition(key, "old", materializer));

            CompositionResult result = await owner.SetPartAsync(Definition(key, "current", materializer));

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(reentrantResult, Is.Not.Null);
            Assert.That(reentrantResult.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(reentrantResult.Issues.Any(issue => issue.Code == CompositionIssueCode.ReentrantMutation), Is.True);
            Assert.That(materializer.Active[key], Is.EqualTo("current"));
            await composer.CloseAsync();
        }
        [Test]
        public async Task ContextCloseFromCommittedObserverIsRejectedAsReentrant()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.reentrant-close"), 1);
            Task<CompositionResult> reentrantClose = null;
            composer.Committed += _ => reentrantClose = composer.CloseAsync();

            await owner.SetPartAsync(Definition(
                ContentKey.Create("visual.reentrant-close"), "visible", materializer));

            Assert.That(reentrantClose, Is.Not.Null);
            Assert.That(reentrantClose.IsCompleted, Is.True,
                "A close requested inside a callback must be rejected without waiting on itself.");
            CompositionResult result = await reentrantClose;
            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(result.Issues.Any(issue => issue.Code == CompositionIssueCode.ReentrantMutation), Is.True);

            await composer.CloseAsync();
        }

        [Test]
        public async Task OwnerCloseRetriesPreEffectDetachFailureWithPrerequisiteClosureIntact()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailDetachBeforeEffectsValue = "dependent",
                FailDetachBeforeEffectsRemaining = 1
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.retry-detach"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.retry-dependency");
            ContentKey dependentKey = ContentKey.Create("visual.retry-dependent");
            await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "dependent", materializer, dependencyKey),
                Definition(dependencyKey, "dependency", materializer)
            });
            materializer.Events.Clear();

            CompositionResult firstClose = await owner.CloseAsync();
            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Faulted));
            Assert.That(materializer.Active.Count, Is.EqualTo(2));

            CompositionResult retry = await owner.CloseAsync();

            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active, Is.Empty);
            Assert.That(materializer.Events, Is.EqualTo(new[]
            {
                "detach:visual.retry-dependent",
                "detach:visual.retry-dependent",
                "detach:data.retry-dependency",
                "release:visual.retry-dependent",
                "release:data.retry-dependency"
            }));

            await composer.CloseAsync();
        }

        [Test]
        public async Task UncertainDetachFailureIsNeverReplayedByASecondClose()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailDetachAfterEffectsValue = "uncertain",
                FailDetachAfterEffectsRemaining = 1
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.uncertain-detach"), 1);
            await owner.SetPartAsync(Definition(
                ContentKey.Create("visual.uncertain-detach"), "uncertain", materializer));

            CompositionResult firstClose = await owner.CloseAsync();
            CompositionResult secondClose = await owner.CloseAsync();

            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(firstClose.EffectsMayHaveApplied, Is.True);
            Assert.That(secondClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(materializer.DetachCalls, Is.EqualTo(1),
                "The callback whose effects may have applied must not be replayed.");
        }

        [Test]
        public async Task FailedReleaseKeepsOwnerIdReservedUntilExplicitCloseRetrySucceeds()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "old",
                FailReleaseRemaining = 2
            };
            CompositionOwnerId ownerId = CompositionOwnerId.Create("owner.release-retry");
            CompositionContribution oldHandle = composer.CreateContribution(ownerId, 1);
            ContentKey key = ContentKey.Create("visual.release-retry");
            await oldHandle.SetPartAsync(Definition(key, "old", materializer));

            CompositionResult update = await oldHandle.SetPartAsync(Definition(key, "new", materializer));
            Assert.That(update.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);

            CompositionResult firstClose = await oldHandle.CloseAsync();
            Assert.That(firstClose.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            bool idReserved = false;
            try
            {
                composer.CreateContribution(ownerId, 1);
            }
            catch (InvalidOperationException)
            {
                idReserved = true;
            }
            Assert.That(idReserved, Is.True);

            CompositionResult retry = await oldHandle.CloseAsync();
            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.NoChange));
            CompositionContribution newHandle = composer.CreateContribution(ownerId, 1);
            CompositionResult staleMutation = await oldHandle.SetPartAsync(
                Definition(ContentKey.Create("visual.stale-owner"), "stale", materializer));
            Assert.That(staleMutation.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That((await newHandle.SetPartAsync(Definition(key, "reused", materializer))).Status,
                Is.EqualTo(CompositionResultStatus.Committed));

            PartMaterialization[] oldReleases = materializer.ReleasedMaterializations
                .Where(materialization => Equals(materialization.Value, "old")).ToArray();
            Assert.That(oldReleases.Length, Is.EqualTo(3));
            Assert.That(ReferenceEquals(oldReleases[0], oldReleases[1]), Is.True);
            Assert.That(ReferenceEquals(oldReleases[1], oldReleases[2]), Is.True);
            await composer.CloseAsync();
        }

        [Test]
        public async Task OwnerIdCanBeReusedAfterPendingReleaseTransfersCleanupOwnership()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                PendingReleaseValue = "pending",
                PendingReleaseIssue = "Provider owns the remaining release work."
            };
            CompositionOwnerId ownerId = CompositionOwnerId.Create("owner.pending-handoff");
            CompositionContribution oldHandle = composer.CreateContribution(ownerId, 1);
            await oldHandle.SetPartAsync(Definition(
                ContentKey.Create("visual.pending-handoff"), "pending", materializer));

            CompositionResult close = await oldHandle.CloseAsync();
            CompositionContribution newHandle = composer.CreateContribution(ownerId, 1);

            Assert.That(close.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleasePending), Is.True);
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(1),
                "Pending transfers cleanup to the provider and must not be retried by the Composer.");
            Assert.That(newHandle.OwnerId, Is.EqualTo(ownerId));
            Assert.That((await oldHandle.SetPartAsync(Definition(
                ContentKey.Create("visual.stale-pending-handle"), "stale", materializer))).Status,
                Is.EqualTo(CompositionResultStatus.Rejected));
            await composer.CloseAsync();
        }

        [Test]
        public async Task ContextCloseRetriesFailedReleaseAndKeepsAdmissionClosedBetweenAttempts()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "retry-on-context-close",
                FailReleaseRemaining = 1
            };
            CompositionOwnerId ownerId = CompositionOwnerId.Create("owner.context-release-retry");
            CompositionContribution owner = composer.CreateContribution(ownerId, 1);
            await owner.SetPartAsync(Definition(
                ContentKey.Create("visual.context-release-retry"), "retry-on-context-close", materializer));

            CompositionResult firstClose = await composer.CloseAsync();
            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(firstClose.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            bool admissionStayedClosed = false;
            try
            {
                composer.CreateContribution(ownerId, 1);
            }
            catch (InvalidOperationException)
            {
                admissionStayedClosed = true;
            }
            Assert.That(admissionStayedClosed, Is.True);

            CompositionResult retry = await composer.CloseAsync();

            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.NoChange));
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(2));
            Assert.That(ReferenceEquals(materializer.ReleasedMaterializations[0],
                materializer.ReleasedMaterializations[1]), Is.True);
        }

        [Test]
        public async Task ContextCloseRetainsDependenciesWhenDependentReleaseFails()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "dependent",
                FailReleaseRemaining = 1
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.dependent-release-pending"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.dependent-release-pending");
            ContentKey dependentKey = ContentKey.Create("visual.dependent-release-pending");
            await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "dependent", materializer, dependencyKey),
                Definition(dependencyKey, "dependency", materializer)
            });

            CompositionResult firstClose = await composer.CloseAsync();

            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(materializer.DestroyedValues, Does.Not.Contain("dependency"));
            Assert.That(materializer.Events.Where(item => item.StartsWith("release:")).ToArray(),
                Is.EqualTo(new[] { "release:visual.dependent-release-pending" }));

            CompositionResult retry = await composer.CloseAsync();

            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.NoChange));
            Assert.That(materializer.DestroyedValues, Is.EqualTo(new object[] { "dependent", "dependency" }));
            Assert.That(materializer.Events.Where(item => item.StartsWith("release:")).ToArray(),
                Is.EqualTo(new[] { "release:visual.dependent-release-pending", "release:visual.dependent-release-pending", "release:data.dependent-release-pending" }));
        }

        [Test]
        public async Task ContextCloseRetryKeepsPrerequisiteWhenDependentReleaseFailsAgain()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "dependent",
                FailReleaseRemaining = 2
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.dependent-release-retry"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.dependent-release-retry");
            ContentKey dependentKey = ContentKey.Create("visual.dependent-release-retry");
            await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "dependent", materializer, dependencyKey),
                Definition(dependencyKey, "dependency", materializer)
            });

            CompositionResult firstClose = await composer.CloseAsync();
            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));

            CompositionResult secondClose = await composer.CloseAsync();

            Assert.That(secondClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(materializer.DestroyedValues, Does.Not.Contain("dependency"));
            Assert.That(materializer.Events.Where(item => item.StartsWith("release:")).ToArray(),
                Is.EqualTo(new[]
                {
                    "release:visual.dependent-release-retry",
                    "release:visual.dependent-release-retry"
                }));

            CompositionResult finalClose = await composer.CloseAsync();

            Assert.That(finalClose.Status, Is.EqualTo(CompositionResultStatus.NoChange));
            Assert.That(materializer.DestroyedValues, Is.EqualTo(new object[] { "dependent", "dependency" }));
            Assert.That(materializer.Events.Where(item => item.StartsWith("release:")).ToArray(),
                Is.EqualTo(new[]
                {
                    "release:visual.dependent-release-retry",
                    "release:visual.dependent-release-retry",
                    "release:visual.dependent-release-retry",
                    "release:data.dependent-release-retry"
                }));
        }

        [Test]
        public async Task OwnerCloseDefersCurrentPrerequisiteUntilOldDependentReleaseSucceeds()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "dependent-old",
                FailReleaseRemaining = 2
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.old-dependent-release"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.old-dependent-release");
            ContentKey dependentKey = ContentKey.Create("visual.old-dependent-release");
            await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "dependent-old", materializer, dependencyKey),
                Definition(dependencyKey, "dependency", materializer)
            });
            CompositionResult replace = await owner.SetPartAsync(
                Definition(dependentKey, "dependent-new", materializer, dependencyKey));
            Assert.That(replace.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);

            CompositionResult firstClose = await owner.CloseAsync();

            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(2));
            Assert.That(materializer.DestroyedValues, Is.Empty,
                "Current resources must wait while the old dependent release remains failed.");
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[] { "dependent-old", "dependent-old" }));

            CompositionResult retry = await owner.CloseAsync();

            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.NoChange));
            Assert.That(materializer.DestroyedValues, Is.EqualTo(
                new object[] { "dependent-old", "dependent-new", "dependency" }));
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[]
                {
                    "dependent-old",
                    "dependent-old",
                    "dependent-old",
                    "dependent-new",
                    "dependency"
                }));
        }

        [Test]
        public async Task ContextCloseDefersCurrentPrerequisiteUntilOldDependentReleaseSucceeds()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "dependent-old",
                FailReleaseRemaining = 2
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.context-old-dependent-release"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.context-old-dependent-release");
            ContentKey dependentKey = ContentKey.Create("visual.context-old-dependent-release");
            await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "dependent-old", materializer, dependencyKey),
                Definition(dependencyKey, "dependency", materializer)
            });
            CompositionResult replace = await owner.SetPartAsync(
                Definition(dependentKey, "dependent-new", materializer, dependencyKey));
            Assert.That(replace.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);

            CompositionResult firstClose = await composer.CloseAsync();

            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(2));
            Assert.That(materializer.DestroyedValues, Is.Empty,
                "Current resources must wait while the old dependent release remains failed.");
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[] { "dependent-old", "dependent-old" }));

            CompositionResult retry = await composer.CloseAsync();

            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.NoChange));
            Assert.That(materializer.DestroyedValues, Is.EqualTo(
                new object[] { "dependent-old", "dependent-new", "dependency" }));
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[]
                {
                    "dependent-old",
                    "dependent-old",
                    "dependent-old",
                    "dependent-new",
                    "dependency"
                }));
        }

        [Test]
        public async Task OwnerCloseWaitsForInFlightDependentReleaseBeforeReleasingPrerequisite()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                BlockedReleaseValue = "dependent-old",
                BlockedReleaseOutcome = PartReleaseOutcome.Failed
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.in-flight-dependent-release"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.in-flight-dependent-release");
            ContentKey dependentKey = ContentKey.Create("visual.in-flight-dependent-release");
            await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "dependent-old", materializer, dependencyKey),
                Definition(dependencyKey, "dependency", materializer)
            });

            Task<CompositionResult> replace = owner.SetPartAsync(
                Definition(dependentKey, "dependent-new", materializer, dependencyKey));
            await materializer.BlockedReleaseStarted.Task;

            Task<CompositionResult> close = owner.CloseAsync();
            await Task.Delay(30);
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(1),
                "Owner close must wait for an in-flight dependent release before releasing its prerequisite.");
            Assert.That(materializer.DestroyedValues, Is.Empty);

            materializer.CompleteBlockedRelease();
            CompositionResult replaceResult = await replace;
            CompositionResult firstClose = await close;

            Assert.That(replaceResult.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            Assert.That(firstClose.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[] { "dependent-old" }));
            Assert.That(materializer.DestroyedValues, Is.Empty);

            materializer.BlockedReleaseValue = null;
            CompositionResult retry = await owner.CloseAsync();

            Assert.That(retry.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.False);
            Assert.That(materializer.DestroyedValues, Is.EqualTo(
                new object[] { "dependent-old", "dependent-new", "dependency" }));
        }
        [Test]
        public async Task OwnerCloseFromAnotherOwnerRetriesFailedDependentBeforeReleasingPrerequisite()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "dependent-old",
                FailReleaseRemaining = 2
            };
            CompositionContribution dependencyOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.cross-release-dependency"), 1);
            CompositionContribution dependentOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.cross-release-dependent"), 2);
            ContentKey dependencyKey = ContentKey.Create("data.cross-release");
            ContentKey dependentKey = ContentKey.Create("visual.cross-release");
            await dependencyOwner.SetPartAsync(Definition(dependencyKey, "dependency", materializer));
            await dependentOwner.SetPartAsync(
                Definition(dependentKey, "dependent-old", materializer, dependencyKey));
            CompositionResult replace = await dependentOwner.SetPartAsync(
                Definition(dependentKey, "dependent-new", materializer, dependencyKey));
            Assert.That(replace.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);

            CompositionResult firstClose = await dependencyOwner.CloseAsync();

            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(2));
            Assert.That(materializer.DestroyedValues, Is.Empty,
                "The prerequisite and replacement must wait while the prior dependent release remains failed.");
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[] { "dependent-old", "dependent-old" }));

            CompositionResult retry = await dependencyOwner.CloseAsync();

            Assert.That(retry.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.False);
            Assert.That(materializer.DestroyedValues, Is.EqualTo(
                new object[] { "dependent-old", "dependent-new", "dependency" }));
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[]
                {
                    "dependent-old",
                    "dependent-old",
                    "dependent-old",
                    "dependent-new",
                    "dependency"
                }));
        }
        [Test]
        public async Task DependencyUpdateWaitsForInFlightDependentReleaseBeforeReleasingPrerequisite()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                BlockedReleaseValue = "dependent-old",
                BlockedReleaseOutcome = PartReleaseOutcome.Failed
            };
            CompositionContribution dependencyOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.in-flight-update-dependency"), 1);
            CompositionContribution dependentOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.in-flight-update-dependent"), 2);
            ContentKey dependencyKey = ContentKey.Create("data.in-flight-update-release");
            ContentKey dependentKey = ContentKey.Create("visual.in-flight-update-release");
            await dependencyOwner.SetPartAsync(Definition(dependencyKey, "dependency-old", materializer));
            await dependentOwner.SetPartAsync(
                Definition(dependentKey, "dependent-old", materializer, dependencyKey));

            Task<CompositionResult> replace = dependentOwner.SetPartAsync(
                Definition(dependentKey, "dependent-new", materializer, dependencyKey));
            await materializer.BlockedReleaseStarted.Task;
            Task<CompositionResult> update = dependencyOwner.SetPartAsync(
                Definition(dependencyKey, "dependency-new", materializer));
            await Task.Delay(30);

            Assert.That(materializer.ReleaseCalls, Is.EqualTo(1),
                "A dependency update must wait for an in-flight dependent release before releasing old resources.");
            Assert.That(materializer.DestroyedValues, Is.Empty);

            materializer.CompleteBlockedRelease();
            CompositionResult replaceResult = await replace;
            CompositionResult updateResult = await update;

            Assert.That(replaceResult.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            Assert.That(updateResult.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(updateResult.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            Assert.That(materializer.DestroyedValues, Is.Empty);

            materializer.BlockedReleaseValue = null;
            CompositionResult close = await composer.CloseAsync();

            Assert.That(close.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.False);
            Assert.That(materializer.DestroyedValues, Is.EqualTo(new object[]
            {
                "dependent-old",
                "dependent-new",
                "dependency-old",
                "dependent-new",
                "dependency-new"
            }));
        }
        [Test]
        public async Task DependencyUpdateDefersCurrentPrerequisiteUntilOldDependentReleaseSucceeds()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "dependent-old",
                FailReleaseRemaining = 1
            };
            CompositionContribution dependencyOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.update-cross-release-dependency"), 1);
            CompositionContribution dependentOwner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.update-cross-release-dependent"), 2);
            ContentKey dependencyKey = ContentKey.Create("data.update-cross-release");
            ContentKey dependentKey = ContentKey.Create("visual.update-cross-release");
            await dependencyOwner.SetPartAsync(Definition(dependencyKey, "dependency-old", materializer));
            await dependentOwner.SetPartAsync(
                Definition(dependentKey, "dependent-old", materializer, dependencyKey));
            CompositionResult replace = await dependentOwner.SetPartAsync(
                Definition(dependentKey, "dependent-new", materializer, dependencyKey));
            Assert.That(replace.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);

            CompositionResult update = await dependencyOwner.SetPartAsync(
                Definition(dependencyKey, "dependency-new", materializer));

            Assert.That(update.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(update.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            Assert.That(materializer.DestroyedValues, Is.Empty,
                "The dependency closure must stay materialized while an older dependent release remains failed.");
            Assert.That(materializer.ReleasedMaterializations.Select(item => item.Value).ToArray(),
                Is.EqualTo(new object[] { "dependent-old" }));

            CompositionResult close = await composer.CloseAsync();

            Assert.That(close.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.False);
            Assert.That(materializer.DestroyedValues, Is.EqualTo(new object[]
            {
                "dependent-old",
                "dependent-new",
                "dependency-old",
                "dependent-new",
                "dependency-new"
            }));
        }
        [Test]
        public async Task ContextCloseRemainsRetryableWhenEarlierDetachEffectsOccurred()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailDetachBeforeEffectsValue = "dependency",
                FailDetachBeforeEffectsRemaining = 1
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.partial-detach"), 1);
            ContentKey dependencyKey = ContentKey.Create("data.partial-detach");
            ContentKey dependentKey = ContentKey.Create("visual.partial-detach");
            await owner.SetPartsAsync(new[]
            {
                Definition(dependentKey, "dependent", materializer, dependencyKey),
                Definition(dependencyKey, "dependency", materializer)
            });

            CompositionResult firstClose = await composer.CloseAsync();
            Assert.That(firstClose.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(firstClose.EffectsMayHaveApplied, Is.True,
                "The dependent detached before its prerequisite failed.");
            Assert.That(materializer.Active.ContainsKey(dependencyKey), Is.True);

            CompositionResult retry = await composer.CloseAsync();

            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active, Is.Empty);
            Assert.That(materializer.Events.Count(item => item == "detach:data.partial-detach"), Is.EqualTo(2));
            Assert.That(materializer.Events.Count(item => item == "detach:visual.partial-detach"), Is.EqualTo(1));
        }

        [Test]
        public async Task UncertainApplyStillReceivesItsFirstDetachDuringContextClose()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { FailAfterApplying = true };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.uncertain-apply-cleanup"), 1);
            ContentKey key = ContentKey.Create("visual.uncertain-apply-cleanup");
            CompositionResult apply = await owner.SetPartAsync(Definition(key, "applied-uncertainly", materializer));
            materializer.FailAfterApplying = false;

            CompositionResult close = await composer.CloseAsync();

            Assert.That(apply.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(close.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.DetachCalls, Is.EqualTo(1));
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(1));
            Assert.That(materializer.Active, Is.Empty);
        }

        [Test]
        public async Task OwnerCloseWaitsForInFlightReleaseBeforeReleasingItsId()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                BlockedReleaseValue = "old",
                FailReleaseValue = "old",
                FailReleaseRemaining = 2
            };
            CompositionOwnerId ownerId = CompositionOwnerId.Create("owner.close-during-release");
            CompositionContribution oldHandle = composer.CreateContribution(ownerId, 1);
            ContentKey key = ContentKey.Create("visual.close-during-release");
            await oldHandle.SetPartAsync(Definition(key, "old", materializer));
            Task<CompositionResult> removal = oldHandle.RemovePartAsync(key);
            await materializer.BlockedReleaseStarted.Task;

            Task<CompositionResult> closing = oldHandle.CloseAsync();
            Assert.That(closing.IsCompleted, Is.False,
                "Owner close must drain a release already in flight for that incarnation.");
            bool reservedDuringRelease = false;
            try
            {
                composer.CreateContribution(ownerId, 1);
            }
            catch (InvalidOperationException)
            {
                reservedDuringRelease = true;
            }
            Assert.That(reservedDuringRelease, Is.True, "Owner ID must stay reserved while the previous release is in flight.");

            materializer.CompleteBlockedRelease();
            await removal;
            CompositionResult firstClose = await closing;

            Assert.That(firstClose.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);
            bool reservedAfterFailedCleanup = false;
            try
            {
                composer.CreateContribution(ownerId, 1);
            }
            catch (InvalidOperationException)
            {
                reservedAfterFailedCleanup = true;
            }
            Assert.That(reservedAfterFailedCleanup, Is.True, "Owner ID must stay reserved while a failed release remains queued.");

            await oldHandle.CloseAsync();
            CompositionContribution newHandle = composer.CreateContribution(ownerId, 1);
            Assert.That((await newHandle.SetPartAsync(Definition(key, "new", materializer))).Status,
                Is.EqualTo(CompositionResultStatus.Committed));
            await composer.CloseAsync();
        }

        [Test]
        public async Task ConcurrentOwnerCloseCallsCannotReleaseIdDuringReleaseRetry()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                BlockedReleaseValue = "old",
                FailReleaseValue = "old",
                FailReleaseRemaining = 2
            };
            CompositionOwnerId ownerId = CompositionOwnerId.Create("owner.concurrent-close-retry");
            CompositionContribution owner = composer.CreateContribution(ownerId, 1);
            ContentKey key = ContentKey.Create("visual.concurrent-close-retry");
            await owner.SetPartAsync(Definition(key, "old", materializer));
            Task<CompositionResult> removal = owner.RemovePartAsync(key);
            await materializer.BlockedReleaseStarted.Task;

            Task<CompositionResult> firstClose = owner.CloseAsync();
            Task<CompositionResult> secondClose = owner.CloseAsync();
            Assert.That(firstClose.IsCompleted, Is.False);
            Assert.That(secondClose.IsCompleted, Is.False);
            bool reservedWhileBlocked = false;
            try
            {
                composer.CreateContribution(ownerId, 1);
            }
            catch (InvalidOperationException)
            {
                reservedWhileBlocked = true;
            }
            Assert.That(reservedWhileBlocked, Is.True);

            materializer.CompleteBlockedRelease();
            await removal;
            await Task.WhenAll(firstClose, secondClose);

            CompositionContribution newOwner = composer.CreateContribution(ownerId, 1);
            Assert.That((await newOwner.SetPartAsync(Definition(key, "new", materializer))).Status,
                Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(3));
            await composer.CloseAsync();
        }

        [Test]
        public async Task TerminalUncertainDetachDoesNotStrandAnUnrelatedFailedRelease()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                FailReleaseValue = "old-resource",
                FailReleaseRemaining = 2,
                FailDetachAfterEffectsValue = "uncertain-resource",
                FailDetachAfterEffectsRemaining = 1
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.mixed-close-failures"), 1);
            await owner.SetPartAsync(Definition(
                ContentKey.Create("a.resource"), "old-resource", materializer));
            await owner.SetPartAsync(Definition(
                ContentKey.Create("a.resource"), "new-resource", materializer));
            await owner.SetPartAsync(Definition(
                ContentKey.Create("z.uncertain"), "uncertain-resource", materializer));

            CompositionResult terminal = await composer.CloseAsync();
            Assert.That(terminal.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            int detachCalls = materializer.DetachCalls;

            CompositionResult retry = await composer.CloseAsync();

            Assert.That(retry.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(retry.Issues.Any(issue => issue.Code == CompositionIssueCode.DetachFailed), Is.True);
            Assert.That(retry.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.False);
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(3));
            Assert.That(materializer.DetachCalls, Is.EqualTo(detachCalls),
                "Retrying an unrelated failed release must not replay terminal detach.");
        }

        [Test]
        public async Task NestedComposerCallbackCannotDeadlockByClosingAnOuterComposer()
        {
            var outerComposer = new CompositionComposer();
            var innerComposer = new CompositionComposer();
            var closeOuterMaterializer = new CloseOuterComposerMaterializer(outerComposer);
            CompositionContribution innerOwner = innerComposer.CreateContribution(
                CompositionOwnerId.Create("owner.inner-composer"), 1);
            var nestedMaterializer = new NestedOperationMaterializer(innerOwner, closeOuterMaterializer);
            CompositionContribution outerOwner = outerComposer.CreateContribution(
                CompositionOwnerId.Create("owner.outer-composer"), 1);
            Task<CompositionResult> outerOperation = outerOwner.SetPartAsync(Definition(
                ContentKey.Create("visual.outer-composer"), "outer", nestedMaterializer));

            bool completedWithoutCycle = await Task.WhenAny(outerOperation, Task.Delay(TimeSpan.FromSeconds(1))) ==
                                         outerOperation;
            closeOuterMaterializer.BreakCycle.TrySetResult(true);
            if (!completedWithoutCycle)
            {
                await Task.WhenAny(outerOperation, Task.Delay(TimeSpan.FromSeconds(2)));
            }

            Assert.That(completedWithoutCycle, Is.True);
            Assert.That(closeOuterMaterializer.CloseResult.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(closeOuterMaterializer.CloseResult.Issues.Any(issue =>
                issue.Code == CompositionIssueCode.ReentrantMutation), Is.True);
            await outerComposer.CloseAsync();
            await innerComposer.CloseAsync();
        }

        [Test]
        public async Task DetachedCallbackTaskDoesNotKeepAnExpiredComposerExecutionScope()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            var allowClose = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CompositionResult> detachedClose = null;
            composer.Committed += _ =>
            {
                detachedClose = Task.Run(async () =>
                {
                    await allowClose.Task;
                    return await composer.CloseAsync();
                });
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.expired-execution-scope"), 1);
            await owner.SetPartAsync(Definition(
                ContentKey.Create("visual.expired-execution-scope"), "visible", materializer));

            allowClose.TrySetResult(true);
            CompositionResult result = await detachedClose;

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active, Is.Empty);
        }

        [Test]
        public async Task CancelledWaiterKeepsLocalResultWhenCloseCompletesBeforeItsContinuationRuns()
        {
            var composer = new CompositionComposer();
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.waiter-scheduler"), 1);
            CompositionResult sharedResult = await owner.SetPartAsync(Definition(
                ContentKey.Create("visual.waiter-scheduler"), "visible", new RecordingMaterializer()));
            var sharedClose = new TaskCompletionSource<CompositionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = new CancellationTokenSource();
            var context = new QueuedSynchronizationContext();
            Task<CompositionResult> wait;
            MethodInfo waitMethod = typeof(CompositionComposer).GetMethod(
                "WaitForCloseAttemptAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(waitMethod, Is.Not.Null);
            SynchronizationContext previousContext = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                wait = (Task<CompositionResult>)waitMethod.Invoke(
                    composer, new object[] { sharedClose.Task, cancellation.Token });
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }

            cancellation.Cancel();
            sharedClose.TrySetResult(sharedResult);
            await Task.Run(() => SpinWait.SpinUntil(
                () => context.PendingCount > 0, TimeSpan.FromSeconds(1)));
            context.Drain();
            CompositionResult result = await wait;

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Cancelled));
            await composer.CloseAsync();
        }

        [Test]
        public async Task FailedReleaseOfCancelledPreparationIsRetainedForOwnerCloseRetry()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer
            {
                BlockedDescriptor = "late-release",
                FailReleaseValue = "late-release",
                FailReleaseRemaining = 1
            };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.staged-release-retry"), 1);
            using var cancellation = new CancellationTokenSource();
            Task<CompositionResult> preparation = owner.SetPartAsync(
                Definition(ContentKey.Create("visual.staged-release"), "late-release", materializer),
                cancellation.Token);
            await materializer.BlockedPreparationStarted.Task;
            cancellation.Cancel();
            materializer.CompleteBlockedPreparation(PartOwnership.Acquired);

            CompositionResult cancelled = await preparation;
            Assert.That(cancelled.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(cancelled.Issues.Any(issue => issue.Code == CompositionIssueCode.ReleaseFailed), Is.True);

            await owner.CloseAsync();

            Assert.That(materializer.ReleaseCalls, Is.EqualTo(2));
            Assert.That(ReferenceEquals(materializer.ReleasedMaterializations[0],
                materializer.ReleasedMaterializations[1]), Is.True);
            await composer.CloseAsync();
        }

        [Test]
        public async Task IdlePerKeyCoordinationStateIsReclaimedAfterHighChurn()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.key-churn"), 1);
            for (int i = 0; i < 256; i++)
            {
                ContentKey key = ContentKey.Create("churn." + i);
                CompositionResult result = await owner.SetPartAsync(
                    Definition(key, "value." + i, materializer));
                Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Committed));
            }

            Assert.That(PrivateMapCount(composer, "_keyGates"), Is.Zero);
            Assert.That(PrivateMapCount(composer, "_latestOperationByKey"), Is.Zero);
            Assert.That(PrivateMapCount(composer, "_keyOperationReferences"), Is.Zero);
            Assert.That((await composer.CloseAsync()).Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(PrivateMapCount(composer, "_keyGates"), Is.Zero);
            Assert.That(PrivateMapCount(composer, "_latestOperationByKey"), Is.Zero);
            Assert.That(PrivateMapCount(composer, "_keyOperationReferences"), Is.Zero);
        }

        [Test]
        public async Task NonOwnerCannotRemoveAnotherOwnersPart()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer();
            ContentKey key = ContentKey.Create("visual");
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.visual"), 1);
            CompositionContribution other = composer.CreateContribution(
                CompositionOwnerId.Create("owner.other"), 2);
            await owner.SetPartAsync(Definition(key, "owned", materializer));
            int releasesBeforeAttempt = materializer.ReleaseCalls;

            CompositionResult unauthorized = await other.RemovePartAsync(key);

            Assert.That(unauthorized.Status, Is.EqualTo(CompositionResultStatus.Rejected));
            Assert.That(unauthorized.Issues.Any(issue => issue.Code == CompositionIssueCode.OwnerDoesNotContributeKey), Is.True);
            Assert.That(materializer.ReleaseCalls, Is.EqualTo(releasesBeforeAttempt));
            Assert.That(materializer.Active[key], Is.EqualTo("owned"));
        }

        [Test]
        public async Task AdoptedPartIsDetachedButMaterializerRetainsItsResource()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { Ownership = PartOwnership.Adopted };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.scene"), 1);
            ContentKey key = ContentKey.Create("scene.visual");
            await owner.SetPartAsync(Definition(key, "scene-object", materializer));

            CompositionResult result = await owner.RemovePartAsync(key);

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Committed));
            Assert.That(materializer.Active.ContainsKey(key), Is.False);
            Assert.That(materializer.DestroyedValues, Does.Not.Contain("scene-object"));
            Assert.That(materializer.RetainedValues, Does.Contain("scene-object"));
        }

        [Test]
        public async Task PostEffectApplyFailureReturnsDegradedResultAndAdvancesRevision()
        {
            var composer = new CompositionComposer();
            var materializer = new RecordingMaterializer { FailAfterApplying = true };
            CompositionContribution owner = composer.CreateContribution(
                CompositionOwnerId.Create("owner.fault"), 1);
            ContentKey key = ContentKey.Create("physical.part");

            CompositionResult result = await owner.SetPartAsync(Definition(key, "part", materializer));

            Assert.That(result.Status, Is.EqualTo(CompositionResultStatus.Degraded));
            Assert.That(result.EffectsMayHaveApplied, Is.True);
            Assert.That(result.Revision, Is.EqualTo(1));
            Assert.That(materializer.Active[key], Is.EqualTo("part"));
            Assert.That(result.Issues.Any(issue => issue.Code == CompositionIssueCode.ApplyFailed), Is.True);
        }

        private static PartDefinition Definition(
            ContentKey key,
            string descriptor,
            IPartMaterializer materializer,
            params ContentKey[] dependencies)
        {
            return new PartDefinition(key, descriptor, materializer, dependencies);
        }

        private static int PrivateMapCount(CompositionComposer composer, string fieldName)
        {
            FieldInfo field = typeof(CompositionComposer).GetField(
                fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, "Expected private coordination state " + fieldName + ".");
            var dictionary = field.GetValue(composer) as System.Collections.IDictionary;
            Assert.That(dictionary, Is.Not.Null);
            return dictionary.Count;
        }

        private sealed class NestedOperationMaterializer : IPartMaterializer
        {
            private readonly CompositionContribution _innerOwner;
            private readonly IPartMaterializer _innerMaterializer;

            public NestedOperationMaterializer(
                CompositionContribution innerOwner,
                IPartMaterializer innerMaterializer)
            {
                _innerOwner = innerOwner;
                _innerMaterializer = innerMaterializer;
            }

            public async Task<PartPreparationResult> PrepareAsync(
                PartDefinition definition,
                PartMaterializationContext context,
                CancellationToken cancellationToken)
            {
                await _innerOwner.SetPartAsync(Definition(
                    ContentKey.Create("visual.inner-composer"),
                    "inner",
                    _innerMaterializer));
                return PartPreparationResult.Prepared(new PartMaterialization("outer", PartOwnership.Acquired));
            }

            public PartEffectResult Apply(
                PartMaterialization candidate,
                PartMaterialization previous,
                PartMaterializationContext context) => PartEffectResult.Applied();

            public PartEffectResult Detach(PartMaterialization current, PartMaterializationContext context) =>
                PartEffectResult.Applied();

            public Task<PartReleaseResult> ReleaseAsync(
                PartMaterialization materialization,
                PartMaterializationContext context,
                CancellationToken cancellationToken) =>
                Task.FromResult(PartReleaseResult.Released());
        }

        private sealed class CloseOuterComposerMaterializer : IPartMaterializer
        {
            private readonly CompositionComposer _outerComposer;
            private readonly TaskCompletionSource<bool> _breakCycle =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> BreakCycle => _breakCycle;
            public CompositionResult CloseResult;

            public CloseOuterComposerMaterializer(CompositionComposer outerComposer)
            {
                _outerComposer = outerComposer;
            }

            public async Task<PartPreparationResult> PrepareAsync(
                PartDefinition definition,
                PartMaterializationContext context,
                CancellationToken cancellationToken)
            {
                Task<CompositionResult> close = _outerComposer.CloseAsync();
                if (!close.IsCompleted)
                {
                    await _breakCycle.Task;
                    return PartPreparationResult.Failed("The test broke a deadlocked cross-composer close.");
                }

                CloseResult = await close;
                return PartPreparationResult.Prepared(new PartMaterialization("inner", PartOwnership.Acquired));
            }

            public PartEffectResult Apply(
                PartMaterialization candidate,
                PartMaterialization previous,
                PartMaterializationContext context) => PartEffectResult.Applied();

            public PartEffectResult Detach(PartMaterialization current, PartMaterializationContext context) =>
                PartEffectResult.Applied();

            public Task<PartReleaseResult> ReleaseAsync(
                PartMaterialization materialization,
                PartMaterializationContext context,
                CancellationToken cancellationToken) =>
                Task.FromResult(PartReleaseResult.Released());
        }

        private sealed class QueuedSynchronizationContext : SynchronizationContext
        {
            private readonly object _sync = new object();
            private readonly Queue<KeyValuePair<SendOrPostCallback, object>> _callbacks =
                new Queue<KeyValuePair<SendOrPostCallback, object>>();

            public int PendingCount
            {
                get
                {
                    lock (_sync)
                    {
                        return _callbacks.Count;
                    }
                }
            }

            public override void Post(SendOrPostCallback callback, object state)
            {
                lock (_sync)
                {
                    _callbacks.Enqueue(new KeyValuePair<SendOrPostCallback, object>(callback, state));
                }
            }

            public void Drain()
            {
                while (true)
                {
                    KeyValuePair<SendOrPostCallback, object> callback;
                    lock (_sync)
                    {
                        if (_callbacks.Count == 0)
                        {
                            return;
                        }

                        callback = _callbacks.Dequeue();
                    }

                    callback.Key(callback.Value);
                }
            }
        }

        private sealed class RecordingMaterializer : IPartMaterializer
        {
            public readonly List<string> Events = new List<string>();
            public readonly Dictionary<ContentKey, object> Active = new Dictionary<ContentKey, object>();
            public readonly List<object> DestroyedValues = new List<object>();
            public readonly List<object> RetainedValues = new List<object>();
            public readonly TaskCompletionSource<bool> BlockedPreparationStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource<bool> BlockedReleaseStarted =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<PartMaterialization> _blockedPreparation =
                new TaskCompletionSource<PartMaterialization>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _blockedRelease =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public string BlockedDescriptor;
            public object BlockedReleaseValue;
            public PartReleaseOutcome BlockedReleaseOutcome = PartReleaseOutcome.Released;
            public string BlockedReleaseIssue;
            public object FailDetachBeforeEffectsValue;
            public int FailDetachBeforeEffectsRemaining;
            public object FailDetachAfterEffectsValue;
            public int FailDetachAfterEffectsRemaining;
            public object CallbackReleaseValue;
            public Func<Task> ReleaseCallback;
            public object FailReleaseValue;
            public int FailReleaseRemaining;
            public object PendingReleaseValue;
            public string PendingReleaseIssue;
            public PartOwnership Ownership = PartOwnership.Acquired;
            public bool FailAfterApplying;
            public int PrepareCalls;
            public int ApplyCalls;
            public int ReleaseCalls;
            public int DetachCalls;
            public readonly List<PartMaterialization> ReleasedMaterializations = new List<PartMaterialization>();

            public async Task<PartPreparationResult> PrepareAsync(
                PartDefinition definition,
                PartMaterializationContext context,
                System.Threading.CancellationToken cancellationToken)
            {
                PrepareCalls++;
                Events.Add("prepare:" + context.Key.Value);
                string descriptor = (string)definition.Descriptor;
                if (descriptor == BlockedDescriptor)
                {
                    BlockedPreparationStarted.TrySetResult(true);
                    PartMaterialization delayed = await _blockedPreparation.Task;
                    return PartPreparationResult.Prepared(delayed);
                }

                return PartPreparationResult.Prepared(new PartMaterialization(descriptor, Ownership));
            }

            public PartEffectResult Apply(
                PartMaterialization candidate,
                PartMaterialization previous,
                PartMaterializationContext context)
            {
                ApplyCalls++;
                Events.Add("apply:" + context.Key.Value);
                Active[context.Key] = candidate.Value;
                if (FailAfterApplying)
                {
                    return PartEffectResult.Failed("Injected failure after attaching the part.", true);
                }

                return PartEffectResult.Applied();
            }

            public PartEffectResult Detach(
                PartMaterialization current,
                PartMaterializationContext context)
            {
                DetachCalls++;
                Events.Add("detach:" + context.Key.Value);
                if (Equals(current.Value, FailDetachBeforeEffectsValue) && FailDetachBeforeEffectsRemaining > 0)
                {
                    FailDetachBeforeEffectsRemaining--;
                    return PartEffectResult.Failed("Injected failure before detach effects.", false);
                }

                Active.Remove(context.Key);
                if (Equals(current.Value, FailDetachAfterEffectsValue) && FailDetachAfterEffectsRemaining > 0)
                {
                    FailDetachAfterEffectsRemaining--;
                    return PartEffectResult.Failed("Injected failure after detach effects.", true);
                }

                return PartEffectResult.Applied();
            }

            public async Task<PartReleaseResult> ReleaseAsync(
                PartMaterialization materialization,
                PartMaterializationContext context,
                System.Threading.CancellationToken cancellationToken)
            {
                ReleaseCalls++;
                ReleasedMaterializations.Add(materialization);
                Events.Add("release:" + context.Key.Value);
                if (ReleaseCallback != null && Equals(materialization.Value, CallbackReleaseValue))
                {
                    await ReleaseCallback();
                }
                if (Equals(materialization.Value, BlockedReleaseValue))
                {
                    BlockedReleaseStarted.TrySetResult(true);
                    await _blockedRelease.Task;
                    if (BlockedReleaseOutcome == PartReleaseOutcome.Pending)
                    {
                        return PartReleaseResult.Pending(BlockedReleaseIssue);
                    }

                    if (BlockedReleaseOutcome == PartReleaseOutcome.Failed)
                    {
                        return PartReleaseResult.Failed(BlockedReleaseIssue);
                    }
                }

                if (Equals(materialization.Value, PendingReleaseValue))
                {
                    return PartReleaseResult.Pending(PendingReleaseIssue);
                }

                if (Equals(materialization.Value, FailReleaseValue) && FailReleaseRemaining > 0)
                {
                    FailReleaseRemaining--;
                    return PartReleaseResult.Failed("Injected release failure.");
                }

                if (materialization.Ownership == PartOwnership.Adopted)
                {
                    RetainedValues.Add(materialization.Value);
                    return PartReleaseResult.Retained();
                }

                DestroyedValues.Add(materialization.Value);
                return PartReleaseResult.Released();
            }

            public void CompleteBlockedPreparation(PartOwnership ownership)
            {
                _blockedPreparation.TrySetResult(new PartMaterialization(BlockedDescriptor, ownership));
            }

            public void CompleteBlockedRelease()
            {
                _blockedRelease.TrySetResult(true);
            }
        }
    }
}
