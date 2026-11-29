# Immersive Composition boundary

## Authority and maturity

This package implements the generic composition-kernel boundary selected by IF-ADR-050 in `com.immersive.framework` and scoped by D03 in the Framework plan. IF-ADR-050 remains the architecture authority; this package does not own Actor, Player, Session, Route, Activity, physical roots, Actor identity, or Framework `RuntimeContentOwner`.

The public contracts owned by this package are **Stable** beginning with
`0.1.0`: `ContentKey`, `PartDefinition`, `PartMaterialization`,
`CompositionOwnerId`, `CompositionContribution`, `CompositionComposer`, result
and delta types, and the materializer interfaces and outcomes. Framework-owned
Actor and Object Entry wrappers remain Experimental; this package version does
not promote them. No Unity asset or serialized schema is introduced. Maturity
is documented here rather than importing the Framework's type attribute,
which would violate the package's dependency boundary.

Although the MAJOR version is `0`, this package deliberately sets a Stable
baseline at `0.1.0`, with a stronger guarantee than the conventional
pre-1.0 development signal. A breaking change requires a MAJOR increment to
`1.0.0`.

Compatibility from this baseline follows these rules:

- PATCH preserves public signatures and documented behavior.
- MINOR adds backward-compatible public APIs or behavior.
- A breaking API, lifecycle, or result change requires an explicit migration
  decision and a MAJOR version.

## Responsibilities

| Contract | Responsibility | Boundary |
|---|---|---|
| `ContentKey`, `PartDefinition` | Identify an opaque part slot and declare the descriptor, materializer, and required keys. | Keys are ordinal and case-sensitive. Empty values, surrounding whitespace, whitespace, and control characters are rejected. The kernel does not interpret key naming conventions. |
| `CompositionOwnerId`, `CompositionContribution` | Scope desired entries to a caller-owned contribution and priority. | A contribution owns its intent, not necessarily the resource or root. An owner ID is reserved while its incarnation is open or Composer-owned cleanup remains. It may be reused after a clean close or a `Pending` provider handoff. A stale handle cannot mutate a later incarnation. |
| `CompositionComposer` | Resolve winning owners, validate the desired dependency graph, serialize synchronous apply/detach effects, track committed parts and revisions. | One Composer represents one consumer-selected content context. The producer retains root lifecycle authority. |
| `IPartMaterializer`, result types | Prepare, apply, detach, and release a part through an explicit provider. | Preparation is asynchronous; apply and detach report whether effects may have occurred; release reports released, retained, pending, or failed. The materialization context identifies full-context close separately from owner close. The provider implements the meaning of `Acquired` and `Adopted`. |
| `CompositionResult`, `CompositionDelta` | Report operation outcome and publish changed keys after a revision is committed. | Revision is monotonic within one Composer. Partial post-effect failures are reported as degraded with `EffectsMayHaveApplied`; the kernel does not claim to roll back external effects. |

## Resolution and commit behavior

- For a key with multiple contributions, the unique highest-priority contribution wins. A tie at the highest priority is rejected before materializer effects.
- Missing dependencies and dependency cycles are rejected before preparation. Updating a dependency includes affected dependents in the operation closure; prerequisites are prepared and applied before dependents, and detached in reverse dependency order.
- Unrelated operations may prepare and commit while another operation waits in asynchronous preparation or release. A short global gate serializes synchronous application effects; keyed gates serialize overlapping dependency closures.
- A later operation invalidates earlier work for the exact overlapping key closure. If a stale preparation eventually returns an acquired resource, that attempt releases it and cannot publish content.
- The `*WhileCurrentAsync` contribution methods accept an optional external-target guard. The Composer checks the initiating target and every guarded winner in the affected dependency closure before preparation, after asynchronous preparation, at the commit boundary, and before and after synchronous effects. Once a guard is observed stale, that owner is invalidated from winner resolution and overlapping work is cancelled; staged acquisitions are released. Later mutations on that contribution are rejected; `CloseAsync` remains available for cleanup. If the target changes after effects begin, the result reports the partial-effect outcome rather than claiming rollback.
- Successful content effects advance one revision and enqueue one ordered delta. Delta handlers are read-only observations; handler exceptions are returned as notification issues and do not undo a committed effect.
- Replaced resources are released after commit notification and outside the global application gate. A materializer must scope release to the exact supplied materialization; release of an old instance must not mutate the replacement.

## Close and cleanup guarantees

- Context close stops admitting contributions as soon as it begins. An already
  cancelled token does not start close. Concurrent callers share one attempt;
  cancelling a caller only cancels that caller's wait, while cleanup continues
  for later callers.
- Context close drains every admitted operation through delta notification and
  asynchronous `ReleaseAsync`, then detaches the parts that remain. Its result
  carries `ReleasePending` and `ReleaseFailed` issues reported by operations it
  drained.
- A failed release remains owned by the Composer and is retried once on each
  explicit owner or context close attempt. Retries use the same
  `PartMaterialization`; a materializer must make release idempotent for that
  exact instance. If the provider returns `Pending`, cleanup transfers to the
  provider and the Composer does not retry it.
- A Failed dependent release defers all later ordered releases, including its
  prerequisites, until retry. This keeps dependencies available while the
  dependent resource remains unresolved.
- A detach failure with `EffectsMayHaveApplied == false` preserves the remaining
  part and dependency closure so a later close can retry it. If effects may
  have applied, the result is terminal `Degraded` and the Composer never calls
  that detach callback again. The producer retains root-release authority and
  the materializer owns exact-resource recovery.
- Calling context close from a materializer or `Committed` callback on the same
  Composer is rejected with `ReentrantMutation` to avoid waiting on the
  operation that is currently invoking the callback.
- A mutation from that callback is also rejected with `ReentrantMutation` when
  its affected keys overlap the invoking operation. Mutations on unrelated
  keys remain available.
  Closing an owner currently referenced by that callback is rejected before
  waiting on its close gate.
- Per-key semaphores and operation generations live only while operations for
  that key are active, including their asynchronous release callbacks. There
  is no global cleanup receipt registry.

## Resource ownership

`PartMaterialization.Ownership` communicates acquisition versus adoption to the materializer. The kernel always asks the corresponding materializer to release its handle after detach or abandoned preparation. For `Adopted`, that provider must retain the externally owned resource rather than destroying it. For `Acquired`, the provider releases only what it acquired. `Provenance` is opaque to the kernel and is intended to preserve exact adoption evidence at an integration boundary.

`PartReleaseOutcome.Pending` and `Failed` are explicit non-success outcomes. Scheduling Unity `Destroy` is not proof of physical destruction; Unity-specific providers must report only the completion level their own contract can establish.

## Framework integration boundary

The intended dependency direction is:

```text
com.immersive.framework
        ↓
com.immersive.composition
```

Framework Core remains the authority for Actor/Player identities, ActorProfile selection, root activation/replacement/release, and lifecycle ownership. In the current Framework source, `ActorCompositionRuntimeBinding` translates authored Base parts into Composer contributions, while the existing Framework materializer and `VisualContentMount` own Unity objects. Scene-provided visuals are adopted with exact provenance. This Actor integration and its Unity materializer remain Framework responsibilities; they are not part of this generic Composition package.

Composition `0.1.0` is declared Stable by this package. The `v0.1.0` tag
workflow signs and verifies the UPM archive, creates a GitHub Release, and
publishes to OpenUPM after the tagged commit reaches `main`; the workflow must
succeed before registry consumers can resolve the release. The Framework 1.3.0
candidate separately declares Composition 0.1.0 as its minimum dependency.
Promoting Framework-owned wrappers and releasing Framework remain separate.

## Validation

The package EditMode fixture covers precedence, dependency validation and
ordering, concurrency and stale completion, external-target invalidation,
close barriers and waiter cancellation, release retry and handoff, detach
failure recovery, owner-ID reuse, and per-key state reclamation. In this
workspace Unity 6000.6.10f1's official EditMode runner imported and compiled the local
package, then passed all 46 Composition tests (0 failed, 0 skipped). The XML reports the
Immersive.Composition.Editor.Tests assembly. The combined local Framework and Composition run passed all 605 tests (Composition 46/46; Framework 559/559) with the temporary project set to CurrentSceneOnly. The declared Unity 6000.5 minimum
has not been exercised. These results do not verify a signed package artifact
or OpenUPM installation.
