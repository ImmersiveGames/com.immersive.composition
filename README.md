# Immersive Composition

`com.immersive.composition` is an independent, engine-free keyed composition
kernel. It reconciles owner contributions into materialized parts without
knowing Unity objects or Immersive Framework lifecycle concepts.

This package declares the Composition-owned kernel contracts **Stable** at
`0.1.0`. The `v0.1.0` tag uses the repository workflow to sign and verify the
UPM archive, create the GitHub Release, and publish the package to OpenUPM after
the tagged commit reaches `main`. This maturity applies only to this package's
public contracts; Framework Actor and Object Entry wrappers remain
Experimental and require a separate Framework release. The package contains
no serialized Unity schema.

## Installation

For local development against this checkout, add the package by local path in
Unity Package Manager. For a registry installation, configure OpenUPM with the
`com.immersive` scope and install `com.immersive.composition@0.1.0` after the
`v0.1.0` release workflow succeeds. The Framework package's minimum
Composition dependency is `0.1.0`; Unity can resolve a later
SemVer-compatible Composition release. Update Package Manager resolution to
refresh the project's lock file.

For Framework development from Git, Unity does not resolve a custom package's
SemVer dependency to another Git package. Declare Composition as a direct
project dependency alongside Framework (and the Framework's other custom Git
dependencies). A Git URL without a ref selects the repository's default
branch, while `Packages/packages-lock.json` records the resolved commit; Unity
does not follow later branch commits until Package Manager updates the package.

When consuming Framework from Git, Composition may also need to be declared
directly in the project manifest to satisfy Unity's Git dependency resolution.
This does not create a parallel Actor runtime: use Framework Actor surfaces
for Framework Actors. Direct use of the Composition API is intended for
independent packages or tools integrating the generic kernel. Framework Actor
lifecycle and integration contracts remain under Framework's IF-ADR-050.

## Core flow

Create one composer for a content root, open an owner contribution, then set or
remove typed content keys. Each part definition supplies an opaque descriptor
and a materializer. The Composer prepares candidates asynchronously, applies
and detaches them synchronously at a serialized commit boundary, increments its
revision for applied effects, publishes ordered changed-key deltas, then asks
materializers to release replaced resources.

```csharp
var composer = new CompositionComposer();
var baseVisual = composer.CreateContribution(CompositionOwnerId.Create("actor.profile"), 0);

CompositionResult result = await baseVisual.SetPartAsync(
    new PartDefinition(ContentKey.Create("visual"), visualDescriptor, visualMaterializer));
```

Contribution owners own desired intent. They do not automatically own the
resources or root represented by a part. Materializers define how acquired and
adopted resources are applied, detached, and released.

Call `SetPartWhileCurrentAsync`, `SetPartsWhileCurrentAsync`, or
`RemovePartWhileCurrentAsync` when an operation is bound to an external target
such as a physical Actor occurrence. The Composer checks the initiating target
and guarded winners in the affected dependency closure after preparation and
throughout the serialized effect phase. A stale contribution is invalidated
when observed, and staged work is released without being applied. `CloseAsync`
remains available for cleanup after the external target is no longer current.

## Boundaries

- Runtime assembly: `Immersive.Composition.Runtime`, with `noEngineReferences: true`.
- Test assembly: focused EditMode tests reference only this runtime assembly and Unity Test Framework.
- No dependency on `com.immersive.framework`, Actor/Player types, UnityEngine, Foundation, Logging, Pooling, Addressables, or global services.
- Unity-facing materializers and Framework integration belong at consumer boundaries and are not included in this kernel.

See [Composition Boundary](Documentation~/Composition-Boundary.md) for behavior,
ownership, compatibility, and validation limits.

## License

Licensed under the [MIT License](LICENSE.md).
