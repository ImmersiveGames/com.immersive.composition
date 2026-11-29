# Changelog

All notable changes to this package are documented here.

## [0.1.1] - 2026-11-29 — Package metadata warning fix

- Removes the root `Documentation~.meta` file so Unity does not recreate a missing metadata directory for the package documentation folder it intentionally excludes. No runtime or public API changes; the Stable contract baseline remains 0.1.0.

## [0.1.0] - 2026-11-28 — Stable Composition kernel

- Promotes Composition-owned public contracts to Stable with a documented PATCH/MINOR/MAJOR compatibility policy. Framework Actor and Object Entry wrappers remain Experimental.
- Adds a shared context-close barrier: new work is rejected during close, admitted operations drain through asynchronous release, caller cancellation stops only that caller's wait, and concurrent close callers join the same attempt.
- Retains failed releases for explicit close retries, transfers `Pending` outcomes to the provider, and prevents replay of uncertain detach callbacks. Pre-effect detach failures preserve retryable dependency state. A failed dependent release defers later releases across retry attempts so prerequisites remain available until dependent cleanup succeeds.
- Allows owner-ID reuse after clean close or provider handoff, keeps IDs reserved while Composer-owned cleanup remains, and makes stale handles inert.
- Rejects same-flow mutations that overlap an active callback operation, preventing reentrant cleanup deadlocks while leaving unrelated keys available.
- Reclaims idle per-key gates and operation generations after the last operation task completes.
- Verification in this workspace: Unity 6000.6.10f1 officially imported/compiled the local package and passed all 46 Composition EditMode tests. Combined local Framework/Composition EditMode passed all 605/605 tests (Composition 46/46; Framework 559/559) with the temporary project set to CurrentSceneOnly.
- The `v0.1.0` tag workflow signs and verifies the UPM archive, creates the GitHub Release, and publishes to OpenUPM after the tagged commit reaches `main`. The local EditMode runs do not cover the declared Unity 6000.5 minimum or a registry-based consumer install.
- The separate Framework 1.3.0 candidate declares Composition 0.1.0 as its minimum dependency; Framework-owned wrappers and their release remain separate.

## [0.1.0-preview.3] - 2026-10-18 — signed GitHub Release published; OpenUPM installability unverified

- Publishes the existing Experimental composition kernel as a signed GitHub Release.
- OpenUPM metadata is present in the merged index change; registry listing and installation of this version have not been verified here.
- No Runtime or public API changes from `0.1.0-preview.2`.
- Registry installs resolve Composition transitively through Framework. Git-source Framework projects declare custom Git dependencies directly in the project manifest; this does not authorize a parallel Actor Composer.

## [0.1.0-preview.2] - 2026-10-18 — local Experimental candidate; unpublished

- Adds owner-scoped external-target guards, including invalidation of stale guarded winners in affected dependency closures, late acquisition cleanup and cancellation during preparation.
- Corrects issue accumulation for read-only `IList<CompositionIssue>` results and adds focused EditMode regressions. The Project Owner reports this local source in the QAFramework 430/430 EditMode run, with Composition 16/16; import of the immutable local tarball remains pending.
- No tag, registry publication or Framework dependency on Framework-owned contracts is introduced.

## [0.1.0-preview.1] - 2026-10-17

- Introduced the Experimental engine-independent keyed composition kernel.
- Added owner-scoped contributions, priority resolution, dependency validation, asynchronous preparation, commit results, deltas, and explicit resource ownership outcomes.
- Added isolated EditMode test sources. Unity import and test execution are pending manual validation.
