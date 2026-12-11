# CKli.Publish.Plugin

`CKli.Publish.Plugin` is the plugin that performs the **remote** side of a release: pushing built
NuGet packages to configured feeds, creating (draft, then finalized) releases on the repository's
Git hosting provider, uploading generated asset files to those releases, and pushing the version
tag and integration branches that make the release visible to everyone else.

## Why

`CKli.Build.Plugin` is deliberately the "conductor" of a build: it resolves what needs building
across a `Roadmap` (or a `FixWorkflow` for patch releases), builds it, packs NuGet packages into
the World's *local* feed (`$Local/<World>/NuGet`, managed by `CKli.ArtifactHandler.Plugin`), and
tags the commit — but it never talks to a remote feed or a Git host. Once it has decided
publication is required, it raises `BuildPlugin.OnRoadmapBuild` / `BuildPlugin.OnFixBuild` with a
`ShouldPublish` flag and expects a listener to do the actual remote work.

`CKli.Publish.Plugin` is that listener. It has no commands of its own — in particular it does
**not** implement `*publish`/`*build fix publish` (those live in `CKli.Build.Plugin`, see its
README) — it is a purely event-driven plugin that turns "what was built locally" into "what is
now public": pushed packages, a pushed version tag, a hosted release, and pushed branches.

It sits downstream of, and depends on:

| Plugin | What `CKli.Publish.Plugin` uses it for |
|---|---|
| `CKli.Build.Plugin` | Source of the `OnRoadmapBuild` / `OnFixBuild` events, `Roadmap`, `BuildResult`, `BuildContentInfo`, `FixWorkflow`. |
| `CKli.ArtifactHandler.Plugin` | `GetConfiguredNuGetFeeds` (World's `<NuGet><Feed>` configuration), `GetAssetsFolder` (where produced asset files live locally), `DestroyLocalRelease` (post-publish cleanup of `$Local`). |
| `CKli.BranchModel.Plugin` | `BranchNamespace` — maps a version's `CSVersionKind` to the `BranchName` (and its `Index`) that owns it, used to pick which configured feeds/senders apply. `BranchName.VersionKind` and `BranchName.ExploratoryName` also place a profile's version on the branch that produced it. |
| `CKli.VersionTag.Plugin` | `EnsureDatabase` / release-info graph used to resolve indirect publication requirements (see caveat below), and the source of the `VersionDeprecated` event. |
| `CKli.HotZone.Plugin` | Indirectly, through `FixWorkflow` (owned by `HotZone`) which `CKli.Build.Plugin` passes along in `OnFixBuild`. |
| `CK.Packaging.Abstractions` | The [`PublishedProfile`](https://github.com/CK-Build/CK-Packaging-Abstractions/blob/stable/CK.Packaging.Abstractions/README.md) contract: the immutable, serializable description of what a publication carries. It arrives transitively through `CKli.Core`. |

Because the plugin only reacts to events, a World doesn't need to configure it explicitly to
"enable" publishing — declaring it (or one of its NuGet package dependents) in the
`<WorldName>-Plugins` solution and letting `CKli.Core`'s constructor injection wire it to
`BuildPlugin` is enough. It has **no XML configuration section of its own** under `<Plugins>` in
the World file; all the configuration it reads (NuGet feeds, push credentials, quality filters)
belongs to `CKli.ArtifactHandler.Plugin`.

## How

### `PublishPlugin` — the entry point

```csharp
public sealed class PublishPlugin : PrimaryPluginBase
{
    public PublishPlugin( PrimaryPluginContext primaryContext,
                           BuildPlugin build,
                           ArtifactHandlerPlugin artifactHandler,
                           BranchModelPlugin branchModel,
                           VersionTagPlugin versionTag ) : base( primaryContext ) { ... }
}
```

`PublishPlugin` derives from `PrimaryPluginBase` (always instantiated) and takes the four
collaborator plugins above through constructor injection. In its constructor it subscribes to:

- `_build.OnRoadmapBuilding.Sync += OnRoadmapBuilding`
- `_build.OnRoadmapBuild.Async += OnRoadmapBuildAsync`
- `_build.OnFixBuild.Async += OnFixBuildAsync`
- `_versionTag.VersionDeprecated.Sync += OnVersionDeprecated`

It defines no `[CommandPath]` methods and does not subscribe to `World.Events` — all of its work
is triggered from these events.

#### `OnRoadmapBuilding` — the gate before any build

Raised once the roadmap is computed, before any build (never for a `--dry-run`, which builds
nothing). For a publication whose `PublishableStatus` is strictly between `AlreadyPublished` and
`BuildingPending`, it computes the gate (`PublishRoadmap.Create`) and, when it is closed, displays
its verdict and fails the command: "Unable to publish: the profile of branch '…' would be
incoherent. Nothing has been built."

This is the refusal that matters. A regular build integrates each `dev/` branch into its base
branch before building it, and tags: the gate refused after the builds left the base branches
moved and `building/`/`local/` tags behind (nothing pushed, but not what the developer left). A
closed gate is known from the roadmap alone (see
[`PublishedProfileBuilder`](#publishedprofilebuilder--the-publication-gate)), so it is refused
before. An open gate displays nothing here: its verdict is displayed once, by `OnRoadmapBuildAsync`.

#### `OnRoadmapBuildAsync` — regular `publish` / `*publish`

First, for every real build (not a `--dry-run`), published or not, it writes the
[local profile](#the-local-profile) of the World.

Then, when `e.ShouldPublish` is true, and the roadmap's `PublishableStatus` is strictly between
`AlreadyPublished` and `BuildingPending` (i.e. there is something publishable and nothing is
blocking it):

1. `PublishRoadmap.Create(monitor, roadmap, versionTag)` computes the **publication gate** (see
   below) and renders its verdict to the screen.
2. Unless `roadmap.DryRun` is set: the gate must be open (`publish.CanPublish`), **the publication
   lock must still be held** (see below), a `PackageSender` is created from the World's configured
   NuGet feeds, a free profile version is minted from the `PublishedFolder` (see
   [The profile version](#the-profile-version)), and `PublishRoadmap.PublishAsync` runs the actual
   publication with a `RoadmapPublisher` and an `IndirectPublisher`.
3. On success, the `FinalProfile` is added to the `PublishedFolder`, the CI profiles it supersedes are
   removed (see [Superseded CI profiles](#superseded-ci-profiles)) and the folder is `Save`d, then
   `World.StackRepository.PushChanges` commits and pushes it along with everything else the Stack
   accumulated. A failure to write the profile file is logged and does **not** fail the publication:
   the publication itself cannot be undone.
4. On failure (closed gate, `packageSender == null`, or `PublishAsync` returning `false`),
   `e.SetFailed()` is called, which fails the owning command.

A `--dry-run` stops after step 1: it only reports. This mirrors how a `BuildingPending` roadmap is
handled — the verdict is displayed, and it is the real publication that fails.

**`BuildPlugin.PublishLease` is checked in step 2 and that check is the hard one.** The command took
the World's `publish` lock before computing anything (see
[The publication lock](../CKli.Build.Plugin/README.md#the-publication-lock-one-publisher-at-a-time-per-world))
and renewed it while the builds ran; here, one `Lease.KeepAlive` decides whether it is still held. A
lost lock fails the command **before the first artifact is pushed** — that is the only place a hard
stop is justified, because everything before it is local and everything after it cannot be undone.
Past that point `PublishRoadmap.PublishAsync` keeps renewing (at each required release, then while the
direct publications run) and only *warns* if it loses the lock: the releases that follow must still reach
their feeds.

#### `OnFixBuildAsync` — `fix build` / `fix publish`

When `e.ShouldPublish` is true, it builds a `FixPublisher` and publishes each `FixWorkflow` target
with its `BuildResult` (a fix workflow is always a flat list of targets, never a dependency
roadmap). On success, and only for a non-CI build:

- Unless `e.KeepBranchOnSuccessfulPublish` is set, every target's local+remote+tracked
  `fix/vMajor.Minor` branch is deleted (`DeleteGitBranchMode.WithTrackedAndRemoteBranch`) — errors
  here are logged but ignored, since intermediate (halted) fix publications must keep their
  pushed branches for a retry, and only the final successful one cleans up.
- `FixWorkflow.DeleteCurrent(monitor, world)` removes the persisted fix-workflow state file.

On failure, `e.SetFailed()` is called.

On success, `OnFixedProfiles` supersedes the published profiles the fix invalidates. A fix publishes
versions that replace the ones it fixes, and older profiles still *carry* those:

1. The fixed packages are `results[i].Content.Produced` at `TargetRepo.ToFixVersion`, superseded by
   `TargetRepo.TargetVersion`. That set is exact because `BuildPlugin.Fix` **forbids** a fix from
   changing its produced package identifiers — the fix's output is the same package set as the version
   it fixes.
2. `PublishedFolder.OnFixedPackages` adds, beside every profile that carries one of them, a profile with
   the same produced packages and the fixed versions replaced.

Three rules govern it, and they are what the method's shape is for:

| Rule | Why |
|---|---|
| The superseded profile is **left untouched**. | A profile records what was actually published; a fix does not change the past. The successor sits beside it. |
| The successor keeps its origin's `Date` and branch, with the next free `ClashNumber` — "as if built the same day". | The publication it describes never happened on its own day; it belongs with the profile it corrects. `CreateSupersedingProfileVersion` does this. |
| A **deprecated profile is locked** and gets no successor. | It is dead: deprecation is monotonic and there is no un-deprecate, so a successor would resurrect produced packages nobody should pick up. |

`fixedPackages` is keyed by `PackageInstance` — the package identifier **and** the version being fixed —
rather than by identifier alone, because **one fix publication can target two Major.Minor lines of the
same repository**. `S1`'s `local_fix_Async` does exactly that: a single workflow carries
`CKt-PerfectEvent ⎇ fix/v0.2 → v0.2.2` *and* `CKt-PerfectEvent ⎇ fix/v0.3 → v0.3.3`, so `CKt.PerfectEvent`
is superseded from `0.2.1` and from `0.3.2` in the same pass. Keyed by identifier those would collide;
keyed by instance each profile picks up the entry matching the version it actually carries.

Within one profile a `Repository` carries a single version across all its packages — a `Repo` has exactly
one solution (`HotZonePlugin` adds one per repo) and a commit bears at most one version — and the fix's
produced identifiers are exactly the fixed version's (`BuildPlugin.Fix` enforces that). So when a
`Repository` is superseded, *all* of its packages move together; the per-package loop is how the
instance-keyed map is consumed, not a way to move only some of them.

The successor also carries its origin's `DirectDependencies` and `TransitiveDependencies`: a fix
successor is a projection of its origin and `OnFixBuildAsync` has no roadmap to recompute them from.
They can therefore be **stale** — a fix that changed an external reference is not reflected — which is
acceptable only because a fix is a minimal patch on a released line. The one thing that cannot be
carried verbatim is an ambiguity anchored on a produced package whose version the fix moves: its anchor
moves with it, and a resolution the superseding version has caught up with stops being a disagreement,
so such an ambiguity shrinks or disappears. `SameProducedPackages` still compares produced packages
only, so none of this affects idempotency.

The `Feeds` are the exception: the successor carries the World's **current** feeds, not its origin's,
since the fixed packages have just been pushed to them. The `Upstreams` are carried like the dependencies:
a fix rebuilds produced packages, it doesn't change what the World is aligned on.

It is idempotent. A retry of an interrupted fix publication finds that some profile already carries the
resulting produced packages — `OnFixedPackages` compares produced packages, not versions — and adds
nothing. As with the other `PublishedFolder` writers, the Stack is then committed with a message naming
the reason and pushed, and a failure to write is logged rather than failing a publication that cannot
be undone.

#### `OnVersionDeprecated` — `version deprecate`

The deprecation of a version and the deprecation of a profile are the same fact seen from the two
sides of the publication: a deprecated version is still *carried* by every profile that was published
with it. `CKli.VersionTag.Plugin` owns the propagation across versions — deprecating a version
deprecates every release that consumes it, transitively — and raises
[`VersionDeprecated`](../CKli.VersionTag.Plugin/README.md#versiondeprecated--the-extension-point-this-plugin-offers)
once every `+deprecated` tag is pushed. This handler mirrors the **whole** result onto the profiles,
which is why the event carries every deprecated release and not only the one the command named:

1. For each of `e.DeprecatedPackages`, and depending on `e.HasExpired`:

   | `HasExpired` | What it means | What the profile gets |
   |---|---|---|
   | false | The deprecation is still to come (`--days <n>`). | `OnDeprecatedPackage` — the profile is **marked**. |
   | true | The version tag is gone and the packages must leave the feeds (`--immediate`, or a date now past). | `OnExpiredPackage` — the profile is **deleted**. |

   Either way a profile is touched only when it carries *exactly* that package at that version, so a
   later profile that carries the same package identifiers in newer versions is left alone.
2. Any file in `LoadErrors` is warned about: it could not be considered at all, so it may still carry
   a deprecated package.
3. If nothing changed, it stops — that is the normal case for a Stack with no publication yet.
   Otherwise `Save` writes (or deletes) the touched files, the Stack is committed with a message that
   names the reason, and `PushChanges` pushes it. The commit is explicit on purpose: `PushChanges`
   alone would record profiles disappearing under "Automatic pre-push commit.".

It takes the event's `Sync` slot: the work is file IO and git, so there is nothing to await. That is a
choice this plugin makes for itself — `VersionDeprecated` is a `PerfectEvent`, so another listener can
take the `Async` or `ParallelAsync` slot without affecting this one.

Both outcomes are idempotent, which is what makes a failed handler safe to retry: `Deprecate` is a
no-op on an already deprecated profile (and there is no un-deprecate), and an expired package finds no
profile left to remove.

**A deprecated profile is locked.** It records what was published and it will never gain a successor:
when the fix workflow starts writing updated profiles, a deprecated one is not a candidate.

### `PublishRoadmap` — the gate and the publish loop

`PublishRoadmap` (in `Roadmap/PublishRoadmap.cs`) wraps a `Roadmap` with its publication gate:

| Member | Meaning |
|---|---|
| `Gate` (`PublishedProfileBuilder`) | Whether the profile this publication would leave on the roadmap's branch is coherent, and what must happen for it to be. |
| `CanPublish` | `Status < PublishableStatus.BuildingPending` and `Gate.IsValid`. |
| `FinalProfile` (`PublishedProfile?`) | The profile this publication carries. Available once `PublishAsync` has run, and on success this is what `PublishPlugin` stores in the `PublishedFolder`. |
| `DirectBuildingAliens` / `DirectAlreadyPublished` | Solutions directly blocking (`BuildingPending`) or already done. |

`PublishAsync` runs three steps, and pushes nothing until all of them are satisfied:

1. `Gate.BuildFinalProfile` builds the profile from the real build and tag content. A conflict here
   aborts the publication.
2. Every `Gate.RequiredPublications` release is published by the `IndirectPublisher`, producers
   first.
3. Every solution whose `PublishableStatus` is `Build` or `PublishRequired` is published by the
   `RoadmapPublisher`, **concurrently**, bounded by the command's `--max-dop` (`RoadmapBuildEventArgs.MaxDop`).

Each release of step 2 starts with a `Lease.KeepAlive` (a no-op until the lease is half over), and step 3
runs under `Lease.KeepAliveWhileAsync`, exactly like the builds: the publications work in the Repos and never
touch the Stack repository. Losing the lock there only warns — by then the publication is under way and cannot
be undone.

#### The parallel publication (step 3)

A publication is atomic **per repository** only: its packages are pushed first (they are never compensated),
then its tag, branch and release, and every failure of that atomic phase is compensated by the publisher (see
[The publishers](#the-publishers--the-actual-publish-loop)). Across repositories there is no compensation, only
an order: a repository is published once its upstreams have been, and nothing new starts after a failure. The
parallel publication keeps exactly that:

- **Each repository waits for the publications of its `BuildInfo.DirectRequirements`.** A requirement that is not
  published by this roadmap waits for its own requirements, so the wait is transitive. Repositories that don't
  depend on each other run concurrently, at most `--max-dop` at once (an `ActivityMonitorAsyncPool`).
- **A failure closes the start gate; it never cancels.** Nothing starts after it and the failed repository's
  consumers are skipped (*"Publication of 'X' skipped: one of its upstream publications failed."*), but the
  publications already running complete normally. Canceling them would be a regression: an
  `OperationCanceledException` in the atomic phase bypasses the compensation and leaves a pushed tag without
  release. So the published set still always contains every upstream of every published repository — it may only
  contain more of the failed repository's siblings than a sequential publication would have.
- **The screen sees what it saw before.** Each publication runs on its own pooled monitor, which is bound to no
  screen: what the publisher would have displayed (warnings, errors, `ScreenType.ScreenTag` infos) is
  collected and relayed to the command's monitor when the publication ends, followed by
  *"Unable to publish 'X'."* on failure.
- **A failing feed is not a failure of the publication order: the other feeds go on.** The `PackageSender`
  closes a feed whose push fails (a quota, an invalid key and an outage apply to every package) and pushes
  nothing more to it. The repository is then `PublishOutcome.PackagesOnly`: its packages are on the open feeds and
  nothing of it is released (no version tag, branch or hosted release), so its version stays a `local/` one. It
  doesn't close the start gate: its consumers are published the same way (their packages reach the open feeds,
  where their upstreams are, and they are not released either, even the ones without packages). A closing error
  names the closed feeds and these repositories: the next publication pushes the missing packages (a feed that
  already has a package skips it) and releases them. A closed feed stays closed, so a feed never receives a
  package whose upstreams it misses.

`ParallelPublishTests` covers a diamond at `--max-dop` 1 and 4, a failure (a non fast-forward branch push)
that is compensated, skips its consumer and leaves its upstream published, and a failing feed (the other feed
receives the packages of a repository and of its consumer, nothing is released, and the next publication
completes them).

### `PublishedProfileBuilder` — the publication gate

A World's **published profile** on a branch is the set of packages it carries there: exactly one
version per package identifier, with every version required by one of them being the one the
profile carries. `PublishedProfileBuilder` (`Roadmap/PublishedProfileBuilder.cs`) decides whether
publishing a roadmap would leave that profile coherent.

The gate works at the **solution** level. Every package a solution produces carries that solution's
single version, and a package identifier is produced by exactly one solution
(`HotGraph.ProducedPackages`), so the version a package carries is a function of its producing
solution — `Roadmap.BuildSolution.TargetVersion`. Package identifiers are only the join key: the
version a consumer was built against comes from its recorded `BuildContentInfo.Consumed` and is
mapped back to the solution that produces it.

`Create(monitor, roadmap, versionTag)` reads the roadmap as it was **before any build**, so a
`--dry-run` gets the same verdict as a real publication. A real publication computes it twice: in
`OnRoadmapBuilding`, before any build, where a closed gate is refused; and in `OnRoadmapBuildAsync`,
after the builds, where it is the gate of the publication (a gate that closed in between is the
safety net: refused, with the `dev/` branches already integrated).

| Member | Meaning |
|---|---|
| `IsValid` | No `Discrepancies`, no `BuildingAliens`, no `MissingArtifacts`. |
| `Discrepancies` (`ImmutableArray<Discrepancy>`) | `(Consumer, Producer, Required, Produced)`: a solution that is not built recorded a requirement that disagrees with the version its producer will produce. Only solutions that are *not* built can disagree — a built solution has its World references rewritten from the `Roadmap.PackageMapping`, which is those very versions. |
| `SolutionsToBuild` | The `Discrepancy.Consumer` solutions. Building them realigns their references. |
| `RequiredPublications` (`ImmutableArray<RepoReleaseInfo>`) | The `local/` releases (built but unpublished, on another branch) that must be published first, discovered by walking `VersionTagPlugin`'s release-info graph from each `IndirectPublishRequired` solution. The releases of the roadmap's own branch that this walk reaches (consumers of a parent branch's release) are excluded: the `RoadmapPublisher` publishes the branch's targets, and an older unpublished release of the branch is superseded by its target. Ordered producers first. |
| `BuildingAliens` | `building/` releases found in that closure — a failed or incomplete build, nothing to publish. Blocking. |
| `MissingArtifacts` | `local/` releases whose artifacts are gone from `$Local` (`RepoReleaseInfo.HasAllLocalArtifacts`): only a rebuild can fix them. Blocking. |
| `AlreadyPublishedAliens` | Already published releases found in that closure — a previous publication was incomplete. Warning only. |

The gate is **per branch**, and only the branch being published is gated: a publication on a cooler
branch always invalidates the profiles of the hotter ones, which heal through their own next build
(`MustBuildReason.UpstreamVersion`). Packages this World does not produce are out of scope — their
alignment belongs to the 'D' discrepancies mapping. This is the version-level counterpart of the
branch invariant demonstrated in [`HotZone-Workflow.md`](../HotZone-Workflow.md): that invariant
heals after the fact, and checking the profile before publishing makes it preventive.

`ToRenderable` returns the verdict, or null when there is nothing to report. Its four release lists
(`RequiredPublications`, `AlreadyPublishedAliens`, `BuildingAliens`, `MissingArtifacts`) are grouped by
branch, one row per branch in the branch model order. For a publication on `juliet` (a child of `mike`):

```
Also publishing 3 releases from parent branches:
  stable  CK-Util/local/v2.0.1
  mike    CK-Core/local/v1.2.0-mike, CK-Auth/local/v0.4.0-mike.0.1--ci.3
```

The publication order (producers first) is not displayed: what matters to the reader is that this
command also publishes releases of other branches. These releases come from parent branches since a
branch missing in a repository is read from its closest existing branch, toward the root. Publishing them
creates no profile on their branch (an `IndirectPublisher` pushes the packages and the version tag only):
that branch's last profile stays coherent but is behind until its next publication.

### `PublishedProfile` — the published profile

`BuildFinalProfile(monitor, roadmap, world, profileVersion, feeds)` builds a
[`CK.Packaging.Abstractions.PublishedProfile`](https://github.com/CK-Build/CK-Packaging-Abstractions/blob/stable/CK.Packaging.Abstractions/README.md) — the serializable **contract**
itself, not a plugin-private type — from the **real** content: `BuildResult` for built solutions,
version tags for the others. The set of package identifiers a solution produces is only known once
it has been built, so this is the only place a complete profile exists.

| Part of the profile | Where it comes from |
|---|---|
| `StackUrl` | `World.StackRepository.OriginUrl`. |
| `World` | `World.Name` (a `LocalWorldName`, hence a `WorldName`). |
| `Version` | `PublishedFolder.CreateNewProfileVersion` — see [The profile version](#the-profile-version). |
| `Repositories` | One `Repository` per `Repo`, keyed by `(Repo.OriginUrl, Repo.CKliRepoId)` and holding the `PackageInstance`s it **produces**. |
| `DirectDependencies` | Every `BuildContentInfo.Consumed` package that the final produced index does not carry. |
| `TransitiveDependencies` | The union of every `BuildContentInfo.Transitive` — NuGet's own resolution — classified against the two sets above. |
| `Feeds` | The World's configured feeds (`ArtifactHandlerPlugin.GetConfiguredNuGetFeeds`), the very ones the `PackageSender` pushes to, mapped by `PackageSender.ToPublishedFeeds`: a feed's `Credentials` becomes its `SecretKey` (a name in the secrets store, never a secret), its `PublicReadCredentials` are copied (they are committed in `nuget.config`). A profile is then enough to obtain its packages. |
| `Upstreams` | The profiles of the World References this World is aligned on: `Roadmap.UpstreamProfiles`, the recorded profiles (`<Reference><Profile /></Reference>`, written by `ckli deps update`) that the Build plugin checked against the direct dependencies before any build. `GetUpstreams` checks them again against the final `DirectDependencies` and the regular `TransitiveDependencies` (only known now): one that disagrees is not named, with a warning. See the Build plugin's [recorded profiles and upstream check](../CKli.Build.Plugin/README.md#the-recorded-profiles-and-the-upstream-check). |

A package always belongs to the repository that *produces* it: a version that appears only because
another solution consumes it is recorded against its producer, never against its consumer. So a
package identifier lands in exactly one `Repository`, which is what the profile's constructor
requires.

Building the profile is also the final check. The nested `ProducedPackages` accumulator registers
every produced package identifier at its solution's version, then every World package identifier a
solution consumes at the version it consumes; a second version for one identifier is a conflict.
`ProducedPackages.Build` logs each one and returns null, so a profile never exists in a conflicting
state and the publication pushes nothing. This is what `Roadmap.PackageMapping`, a function of the
package identifier, cannot express — a single repository consuming the same package identifier in
two versions through conditional package references across target frameworks, in particular.

#### What the repositories consume

Beyond what they produce, the profile records what its repositories **consume**.

`DirectDependencies` is every `BuildContentInfo.Consumed` package that this publication does not
produce, accumulated by the nested class of the same name. Its filter is the **final produced index**,
never `roadmap.Graph.ProducedPackages`: the graph only sees a project as packable once something in
the stack references it, so it under approximates what a solution produces, and a stale reference in a
frozen `Consumed` would then make a produced identifier look external — which the profile's constructor
rejects with an `ArgumentException`. One extra pass over the solutions makes the invariant hold by
construction.

That set is expected to be coherent — one version per identifier — because the 'D' discrepancies
mapping aligns every clashing external reference onto the greatest one and a solution that disagrees is
forced to build. So its conflict branch is an assertion with a message rather than a gate, and the
message names **both** colliding repositories and versions: the 'D' guarantee runs through the *shallow*
read of the project files while this set comes from the MSBuild evaluated `Consumed`, and the two can
diverge — a repository this publication did not rebuild keeps a frozen `Consumed`, and a genuine NuGet
version range resolves to something other than the project's text.

`TransitiveDependencies` is what a restore brings beyond those: the union of every repository's
`BuildContentInfo.Transitive`, which is NuGet's own answer rather than a computed closure (see
[the ArtifactHandler plugin](../CKli.ArtifactHandler.Plugin/README.md#recording-what-a-build-produced--buildcontentinfo--buildresult)). The nested
`TransitiveDependencyUnion` puts those answers side by side and classifies each identifier:

- **already carried** by `ProducedPackages` or `DirectDependencies` — only a resolution *greater* than
  that entry is recorded, as an ambiguity anchored on it. A smaller one is invisible to a restore, and
  "an identifier is both stated and transitively resolved" is the common case: burying the list with it
  would make it useless.
- otherwise **one** resolved version — a `Regular` entry; **several** — an ambiguity resolved from the
  transitive packages themselves, at the greatest of them (NuGet's highest-wins across the packages a
  consumer takes together).

A `VersionResolution` names the repositories that resolved it, by their `Repo.CKliRepoId`. Two of them
contribute nothing at all: a repository that produces no package has no `Repository` entry in the
profile, so a resolution could not name it; and a repository whose build predates the
`--include-transitive` capture has no set — `HasTransitive` false means *unknown*, which is not *empty*.

Disagreement here is expected rather than exceptional: the 'D' mapping aligns the **direct** external
references across repositories, not their transitive resolutions. Two repositories whose graphs differ
legitimately land on two versions of a package neither of them references, and a single repository does
it alone when two of its target frameworks resolve differently. These are external packages nobody here
references and there is nothing to do about them, so they are logged (an `Info`, that doesn't reach the
screen) and never gated: the profile records them anyway.

### The profile version

A profile's version is the version of the **publication**, not of anything it carries: several
repositories at several versions are published together, so no package version can name the set.
`PublishedFolder.CreateNewProfileVersion(branchKind, exploratoryName, isCIBuild)` mints it from the
day of the publication. It is a `TimeVersion` (see
[CK.Packaging.Abstractions](https://github.com/CK-Build/CK-Packaging-Abstractions/blob/stable/CK.Packaging.Abstractions/README.md#timeversion)),
not a package version:

- The first three parts are the (utc) `Year.Month.Day` — `2026.9.11` is the 11th of September 2026.
- The `ClashNumber` tells apart the publications of the same day on the same branch: the first one has none
  (`2026.9.11`), the next ones have it as a fourth part (`2026.9.11.1`, `2026.9.11.2`). It is minted **above
  every version already used that day on that branch** - never in a hole. A file that exists but cannot be read counts as used, since `Save` would
  replace it. The regular and the CI form of a branch **share** that counter (they have the same
  `TimeVersion.BranchName`): a number is never reused, so a version keeps identifying one publication even
  though a superseded CI profile gets deleted - see [Superseded CI profiles](#superseded-ci-profiles).
- `branchKind`, `exploratoryName` and `isCIBuild` come from what is actually built
  (`roadmap.Graph.BranchName.VersionKind`, `roadmap.Graph.BranchName.ExploratoryName` and
  `roadmap.IsCIBuild`), so the version belongs to the branch that produced it — and that is what
  places its file:

| Branch built | CI | Profile version | File |
|---|---|---|---|
| root (`stable`) | no | `2026.9.11` | `Published/v2026.9.11.json` |
| root (`stable`) | yes | `2026.9.11--ci.0` | `Published/v2026.9.11--ci.0.json` |
| `alpha` | no | `2026.9.11-alpha` | `Published/alpha/v2026.9.11-alpha.json` |
| `alpha` | yes | `2026.9.11-alpha.0.ci.0` | `Published/alpha/v2026.9.11-alpha.0.ci.0.json` |
| `explo/spike` | no | `2026.9.11-0.spike` | `Published/explo/spike/v2026.9.11-0.spike.json` |

The CI number is always 0: the `ClashNumber` is what distinguishes two publications of the same day on the
same branch, so a CI profile never collides with the non-CI one that sits beside it.

The profiles published before the `TimeVersion` have a `Year.DayOfYear.Number` version (`2026.254.0`) and file
name. `PublishedFolder` reads them as their `TimeVersion` (`2026.9.11`) and its next `Save` (the next
publication, deprecation or fix, or the index rebuild after a merge of the Stack) moves them to their current
file name: this is not a change of a profile, `Save` doesn't count it. The readers of other Stacks
(`ckli deps update`) convert the legacy versions of an index or a profile the same way.

### Superseded CI profiles

Every CI build publishes a profile, so without pruning a folder would grow by one file per CI build -
and the index is fetched by whoever reads the World from outside. `PublishedFolder.RemoveSupersededCIProfiles(publishedVersion)`
is called by `PublishPlugin` between the `Add` and the `Save` of a publication:

| The publication | Removes |
|---|---|
| a CI one | the CI profiles that **precede** it on its own branch |
| a non-CI one | **every** CI profile of its own branch |

Only the alive profiles are considered - a `IsDeprecated` one is a record of a problem and is left
alone - non-CI profiles are never removed, and another branch is never touched. Deleting rather than
keeping is what `OnExpiredPackage` already does, and for the same reason: a superseded CI publication
describes a state that no longer applies, whose packages the CI feeds eventually unlist. The folder is
in the Stack repository, so a removed profile stays in its history.

The invariant this leaves is what makes a reader simple: **at most one alive CI profile per branch, and
it is newer than every non-CI publication of that branch**. A consumer that wants the CI line can take
the CI profile it finds in the index at face value, with no "is it superseded" arithmetic. Note that
pruning never removes the maximum version, which is what keeps the shared `Patch` counter above
(a freed number is never reused) derivable from the folder itself.

### The local profile

Between two publications, the repositories of a World reference CI or `local/` versions that no published profile
carries. A tool that works on a solution against a profile (the CK configurator, which matches the versions a solution
references with the profiles of its World) needs one that carries them: the local profile is the World as it is built
on this machine.

- **Where:** `PublishPlugin.LocalProfilePath`, the `StackLayout.GetLocalProfilePath` contract of
  `CK.Packaging.Abstractions`: `$Local/LocalProfile.json`, `$Local/@{LTS}/LocalProfile.json` for a Long Term Support
  World. `$Local` is git ignored: the file is never pushed, never in a `Published` folder nor in an index.
- **When:** after every successful build, CI or regular, published or not (before the publication, which may fail),
  including a `--focus` build that stopped after its focus (the `RoadmapBuild` event is raised for it). A failed build
  doesn't raise the event: the file is left as it is. It is replaced atomically (a temporary file, then a move). Being
  unable to write it is a warning: the build succeeded.
- **What:** a regular `PublishedProfile`, built by `PublishedProfileBuilder.BuildLocalProfile` from the whole roadmap,
  every solution of the World: a built solution brings its build result, the other ones their last build on the branch
  (or on a parent one), so the file describes the whole World and not only what the last build built. A solution out
  of a `--focus` brings its last build too; a `+fake` or `+deprecated` last build brings nothing. Its tombstones and
  retired packages are computed as for a publication, its `Upstreams` are the checked ones of the roadmap (none for a
  CI build, which checks no upstream).
- **Its feeds:** the local feed first (named `$Local`, the absolute path of `$Local/NuGet`: the packages built and
  not yet published), then the World's feeds (for the released ones).
- **Its version:** unique per local build, as a published version names one content (a tool that identifies a
  profile by its version, the CK configurator, sees a rebuild as a new profile). The build date, an exploratory branch
  name that marks it (`local` for the root branch, `{branch}-local` for the other ones) and a CI number:
  `2026.12.11-0.local.0.ci.0`, `2026.12.11-0.alpha-local.0.ci.3`, `2026.12.11-0.uc-local.0.ci.1` for `explo/uc` (see
  `PublishPlugin.CreateLocalProfileVersion`). The CI number is 0 for the first local profile of a date and a branch,
  the previous file's plus one when it has the same date and branch (another date or branch, no previous file or an
  unreadable one: 0). A build that writes nothing (a failure, a `--dry-run`) doesn't consume a number. The branch name
  only tells a local profile apart from the published ones when they are side by side.
- **Not gated:** a local build may hold discrepancies (a repository out of a `--focus` built against a previous version
  of a package that has been rebuilt since, two versions of an external package). The profile carries the produced
  versions (the greatest external one) and one warning lists the discrepancies. A reader matches the produced versions:
  it doesn't need the coherent closure that a publication guarantees.

### `PublishedFolder` — where the profiles live

`PublishedFolder` (`PublishedFolder.cs`) is the mutable set of profiles stored as Json files under the
World's `LocalWorldName.SharedDataFolder` — `.PublicStack/Published` for the default World and
`.PublicStack/{LTSName}/Published` for a Long Term Support one — exposed by
`PublishPlugin.PublishedFolder` and created on demand. Files are read
lazily and every modification (`Add`, `Remove`, `Deprecate`, `OnDeprecatedPackage`,
`RemoveSupersededCIProfiles`) stays in memory
until `Save` writes the added and updated ones and deletes the files of the removed ones.
`GetProfileFilePath` delegates to the abstraction's `PublishedProfile.GetProfilePath`, so a profile
file is always at the canonical path for its version — `LoadAll` ignores any `*.json` that is not.

It is **World scoped, not Stack scoped**: the Worlds of a Stack publish independently, so their profiles
share neither a folder, nor an index, nor the next free `Version` Patch of the day. That is the same
`SharedDataFolder` convention the plugin solution (`{SharedDataFolder}/{World}-Plugins`) and the
CommonFiles folder (`{SharedDataFolder}/Common`) already follow — and a consumer reading a reference's
published index therefore reads `{LTSName}/Published/index.json` for an LTS World.

The folder is **bound to its World**: `ckli world lts create` moves the default World's `Published/` to the new
LTS World's `{LTSName}/Published/` (a creation step of the `CreateLTS` handler): what has been published so far is
below the cut, so it belongs to the LTS World. The default World is left with an empty folder and an empty
`index.json` - so that a reader tells "nothing published yet" from "no such folder" - until its first publication.
That empty index already names the new LTS World (see [the LTS Worlds](#the-lts-worlds-in-the-default-worlds-index)
below).

Because the folder lives inside the Stack repository's working folder, the
`World.StackRepository.PushChanges` that follows a successful publication commits and pushes the new
profile. `Tests/Plugins.Tests`' `PublishedFolderTests` covers the folder on its own and
`PublishedProfileTests` covers what a real publication leaves in it and what a `version deprecate`
does to it.

Three entry points write to it: `OnRoadmapBuildAsync` adds a profile and removes the CI ones it
supersedes,
[`OnVersionDeprecated`](#onversiondeprecated--version-deprecate) marks the ones that carry a deprecated
package — or removes them, once that deprecation has expired — and
[`OnFixBuildAsync`](#onfixbuildasync--fix-build--fix-publish) supersedes the ones a fix invalidates.
`OnDeprecatedPackage`, `OnExpiredPackage` and `OnFixedPackages` are the package-oriented mutators that
back those, and all three read every file.

#### `index.json` — the folder's own reflection

`Save` refreshes `Published/index.json` whenever at least one profile file actually changed (that file is
not counted in what it returns). `CreateIndex` is what it writes: a
[`PublishedIndex`](https://github.com/CK-Build/CK-Packaging-Abstractions/blob/stable/CK.Packaging.Abstractions/README.md#publishedindex)
of every profile this folder holds, which is the abstraction's type — the format, the group names and
the ordering are defined there, once, and this folder only decides *when* to write it and *where*.

That split is the point: the index is written here and read by **whoever looks at this folder from
the outside**, including another World, with `PublishedIndex.Parse` and without this plugin.

- **The index is a reflection, never a source.** `PublishedFolder` writes it and never reads it back:
  `LoadAll` only accepts a file whose whole name is a version, and `index` is not one. Delete it and the
  next `Save` that changes something puts it back; nothing else notices.
- Since the grouping is a pure function of the versions, a hand-edited index cannot quietly survive:
  `PublishedIndex.Read` checks each group name against the versions it holds.
- `IndexFileName` here is `PublishedIndex.IndexFileName`, and `IndexFilePath` is that name at the
  `RootPath`.
- **The index merges by union.** Two developers who publish on the same branch both add their version at
  the top of the same list, so a regular merge of the Stack conflicts there - and only there, since every
  profile is a new file. The plugin's `Initialize` makes sure the Stack's `.gitattributes` holds
  `IndexMergeAttributeLine` (`**/Published/index.json merge=union`): the merge then keeps the lines of both
  sides, CKli's pull as well as a plain `git pull`. The union is not an index (its order and even its Json
  may be broken), so `RebuildIndex` is called on every World's Published folder that a merge of the Stack
  touched and the result is committed before anything can push it: by `Initialize` for the merge done when
  the Stack was opened (`StackRepository.MergedPaths`), by the `World.Events.StackMerged` handler for a later
  one (the pull a publication does under its lock).
- **A Stack that cannot be pushed fails the publication.** The publication itself is done, but the remotes
  don't describe it: the error asks for a `ckli push --stack-only`.

#### The LTS Worlds in the default World's index

A consumer that only knows a Stack url can't list its Worlds: a raw url can't list a folder, and the default
World's definition file doesn't name the LTS ones. So the default World's `Published/index.json` names them in
its `PublishedIndex.LTSWorlds` (`"LTSWorlds": [ "@net8" ]`): the Stack url leads to this index, it is the entry
point.

- **Who:** `PublishedFolder.LTSWorldsProvider` is called each time the index is created. Only the default World's
  folder has one (`PublishPlugin.PublishedFolder`, and the folder `RebuildIndex` uses after a merge): the LTS Worlds
  of `StackRepository.WorldNames` that have a `Published` folder - a World that never published has nothing to read.
- **When:** every write of the default World's index (its publications, deprecations, fixes, the rebuild after a
  merge), and the `CreateLTS` creation step: the emptied index names the new LTS World (whose definition file is
  not written yet), otherwise it would stay invisible until the default World publishes again. That step also
  makes sure the new LTS World has its own index.
- **What doesn't:** a publication of an LTS World writes only its own index, without the list: the default
  World's list names Worlds, not versions, and it doesn't change.

The suffix that separates a branch's CI builds from its regular versions (`alpha-ci`, `explo/spike-ci`,
`(stable-ci)`) cannot collide with a branch name, and that guarantee is enforced on this side: an
exploratory name that ends with `-ci` — or starts with `ci-` — is refused by
`SVersion.IsReservedExploratoryName`, applied on the version side (`SetExploratoryName` and the parser)
and on the branch side (`branch open`, `AddOrUpdateExplo` and the BranchModel configuration).

### The publishers — the actual publish loop

`BasePublisher` (`Publisher/BasePublisher.cs`) holds the shared mechanics for one repository's
release, in this order: resolve the `GitHostingProvider`, check `HasAllArtifacts`, push the produced
packages through `PackageSender`, re-apply the `local/` tag as the final `v{version}` one, push the
tag, create a draft release, push the branch (with any deferred ref-specs), upload the asset files,
finalize the release, and finally `DestroyLocalRelease` to clean up `$Local` — unless
`KeepLocalReleaseAfterPublish` is configured (see [Configuration](#configuration)). Every failure
after the tag is pushed compensates: the draft release is deleted and the pushed tag removed.

Its result is a `PublishOutcome`: `Published`, `Failed`, or `PackagesOnly` when the packages are on the open
feeds only (a feed is closed, see [`PackageSender`](#packagesender--routing-packages-to-nuget-feeds)) or when the
caller asks for it (an upstream is not released): the publication stops after the packages, before the tag.

The three concrete publishers differ only in which Git branch they push, and how:

| Publisher | Branch | Branch handling |
|---|---|---|
| `RoadmapPublisher` | Resolved from the version through the World's `BranchNamespace`: the regular branch for a non-CI version; for a CI one, the `dev/` branch when it exists (locally or on the remote), the regular one otherwise — the build reads `dev/` or its regular branch the same way, and a `dev/` branch created on the regular tip to build a `--ci.0` is deleted as useless by the next command. | Non-CI: pushes the regular branch and deletes the remote `dev/` branch that was just integrated. Also pushes the `+fake` base tag when the version is a prerelease or CI one. |
| `FixPublisher` | The explicit `fix/vMajor.Minor` branch of the Fix Workflow, which is not resolvable from the version. | None: no `dev/` cleanup, no extra tag. |
| `IndirectPublisher` | Resolved from the version like `RoadmapPublisher`. | None beyond the base branch rule below: these releases belong to a branch the current operation is not working on, so touching its branches would be a side effect nobody asked for. |

**A `dev/` branch never reaches the remote without its base.** Whatever the publisher, when the pushed branch is
a `dev/` one, `BasePublisher` pushes its base along with it if the remote doesn't have it (and makes it track
`origin`): another clone would otherwise fetch an orphan `dev/` branch. The base always exists locally: the
BranchModel's `AutoFixDevBranch` recreates a missing one before anything is built, and when it is false the
missing base is an issue that stops the build.

`World.StackRepository.PushChanges` is called by `PublishPlugin` after a successful publication —
publishing also pushes whatever the Stack repository itself accumulated.

### `PackageSender` — routing packages to NuGet feeds

`PackageSender` (internal, `PackageSender.cs`) decides *which* NuGet feeds a given package version
should be pushed to, and does the pushing:

```csharp
public Task<SendResult> SendAsync( IActivityMonitor monitor, SVersion version,
                                   ImmutableArray<string> packageNames, CancellationToken cancel );
```

`SendResult` is `Sent` (every feed that accepts the version has the packages), `MissingFeeds` (they are on the
open feeds only) or `Failed` (no feed accepts the version, or a feed's secret could not be resolved).

- `PackageSender.Create(monitor, artifactHandler, branchModel, secretsStore)` reads all feeds via
  `ArtifactHandlerPlugin.GetConfiguredNuGetFeeds`.
- `SendAsync` resolves the version's `BranchName` through `BranchNamespace.FindRequired`, then
  gets or lazily builds a `Sender` for that `(BranchName.Index, isCI)` pair (an array indexed by
  `2 * branchIndex + (isCI ? 1 : 0)`, built once under a `Lock`).
- A `Sender` is the set of `NuGetFeedClient`s for feeds whose `Credentials` is non-null (which is
  always an API key: `NuGetFeed`'s constructor enforces it) and whose `PushQualityFilter` accepts the version's
  `CSVersionKind`/CI flag (`NuGetFeed`/`PushQualityFilter` are defined and documented in
  `CKli.ArtifactHandler.Plugin`'s README). If no feed matches, this is an error (`monitor.Error`),
  not a silent no-op.
- `Sender.SendAsync` resolves each package name to its local `.nupkg` path
  (`ArtifactHandlerPlugin.LocalNuGetPath / "{package}.{version}.nupkg"`) and pushes to every
  matching client that is not closed **in parallel** (`Task.WhenAll`).
- **A feed whose push fails is closed** for the lifetime of the `PackageSender` (one publication):
  *"Failed to push packages to feed 'X': nothing more is pushed to it, the other feeds go on."*. The following
  sends skip it and answer `MissingFeeds`; `ClosedFeeds` lists them. The publishers turn `MissingFeeds` into
  `PublishOutcome.PackagesOnly` (see [The parallel publication](#the-parallel-publication-step-3)); the
  `IndirectPublisher` and the `FixPublisher` keep failing on it.

### The feed clients

`NuGetFeedClient` and its `LoggerAdapter` belong to
[`CKli.ArtifactHandler.Plugin`](../CKli.ArtifactHandler.Plugin/README.md#nugetfeedclient--talking-to-a-feed),
where the `NuGetFeed` they talk to is defined: a consumer that only wants to look up the versions of a
package has no business depending on the publication plugin. This plugin obtains its clients from
`NuGetFeed.CreatePushClient( monitor, secretsStore )`, which resolves the API key and answers null (having
said why) when it cannot.

## Configuration

`CKli.Publish.Plugin` declares a single optional `<Plugins>` element of its own:

```xml
<Plugins>
  <Publish KeepLocalReleaseAfterPublish="true" />
</Plugins>
```

| Attribute | Default | Effect |
|---|---|---|
| `KeepLocalReleaseAfterPublish` | `false` | When true, `BasePublisher` skips the final `DestroyLocalRelease`, so the packages a build produced stay in the `$Local` NuGet feed after they have been published. Useful to keep experimenting with the produced artifacts, and for a test that needs a published version to remain locally available. It is **not** enabled by default for tests: `Tests/Plugins.Tests` is validated with the cleanup on (see the note below), so a test opts in through its own `pluginConfigurationEditor`. |

This is a *plugin attribute*: `ckli plugin info` describes its current value and
[`ckli plugin set KeepLocalReleaseAfterPublish true`](../../CKli.Core/CKliCommands/README.md#plugin-set-name-value)
(or `ckli plugin unset KeepLocalReleaseAfterPublish`) writes it without editing the World definition
file by hand.

Everything else that governs where and how packages are pushed lives under
`CKli.ArtifactHandler.Plugin`'s
`<ArtifactHandler><NuGet><Feed .../></NuGet></ArtifactHandler>` element (feed URL,
`PushQualityFilter`, `Credentials` naming a secret resolved via `ISecretsStore`) — see that
plugin's README for the exact shape. Git-hosting credentials (used to create releases) are
likewise resolved through `GitRepositoryKey` / `ISecretsStore`, documented in `CKli.Core`'s
`GitHosting` folder.

## Known rough edges (from the code)

- The gate's failure paths are only partly covered. `Tests/Plugins.Tests/IndirectPublicationTests`
  reaches `PublishableStatus.IndirectPublishRequired` (the `RequiredPublications` published by the
  `IndirectPublisher`) and a gate closed by `MissingArtifacts`, refused before any build. A gate
  closed by `Discrepancies` or `BuildingAliens`, and `BuildFinalProfile`'s conflict branch, are
  exercised only by reasoning.
- `NuGetFeedClient.DeleteAsync` (in `CKli.ArtifactHandler.Plugin`) is fully implemented but never
  invoked by `PackageSender` or any publisher — there is no CKli-level command that deletes/unlists a
  published package version.
- `BasePublisher`'s `$Local` cleanup is driven by the `KeepLocalReleaseAfterPublish` configuration above,
  false by default (the cleanup runs): `Tests/Plugins.Tests` is green with the cleanup, and setting it to true
  makes `S2.intermediate_build_error_Async`'s `ckli publish` fail. Whether that test or the intended behavior is
  wrong is open.
