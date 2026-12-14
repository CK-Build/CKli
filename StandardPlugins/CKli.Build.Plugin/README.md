# CKli.Build.Plugin

**CKli.Build.Plugin** is the StandardPlugin that turns a set of Git repositories into a **build roadmap** and executes it:
it decides, repository by repository, whether a build is required, computes the version to produce, updates inter-repo
package references, runs `dotnet build`/`test`/`pack`, and publishes the resulting packages to the World's local NuGet
feed. It is the computational heart of the CKli build pipeline; it does not push anything to a remote feed or Git hosting
provider - that is [`CKli.Publish.Plugin`](../CKli.Publish.Plugin)'s job.


## Why

A Stack typically contains many repositories with cross-dependencies (a `CK.Core` change must ripple through everything
that references it). Building "the right things in the right order" by hand is error-prone: you must know which
repositories changed, which of their consumers need a new package version, in what order to build them so that each one
consumes the freshly-built version of its dependencies, and whether tests already passed on a given commit so they don't
need to be re-run.

`CKli.Build.Plugin` automates this:

- It reuses the dependency graph computed by [`CKli.HotZone.Plugin`](../CKli.HotZone.Plugin) (the `HotGraph`) and layers a
  **`Roadmap`** on top of it: for every solution in the graph it decides *whether* it must be built, *why*, and *what
  version* it must produce.
- It drives the actual build (`dotnet build`/`test`/`pack`) through a per-Repo **`RepoBuilder`**, coordinates parallel
  builds with a bounded degree of parallelism, and updates each repository's `.csproj` package references to point to the
  versions that were just built (or reused).
- It exposes extensibility events (`OnRoadmapBuilding`, `OnRoadmapBuild`, `OnFixBuild`) that let other plugins refuse a
  roadmap before it is built, and react once a build succeeds - in practice this is how `CKli.Publish.Plugin` gets
  triggered: `CKli.Build.Plugin` computes and builds, and on success fires the event that the publish plugin listens to. Building and publishing are deliberately two different
  plugins so that "build" stays a repeatable, side-effect-contained computation while "publish" owns the sensitive,
  one-shot act of pushing artifacts to the world.

### Ecosystem

`BuildPlugin` is constructor-injected with (and therefore depends on) several other StandardPlugins:

| Plugin | Used for |
|---|---|
| [`CKli.VersionTag.Plugin`](../CKli.VersionTag.Plugin) (`VersionTagPlugin`) | Reads/writes version tags (`VersionTagInfo`, `CommitBuildInfo`, `TagCommit`), the source of truth for "what version is this commit/build". |
| [`CKli.BranchModel.Plugin`](../CKli.BranchModel.Plugin) (`BranchModelPlugin`) | Resolves branch names into the World's branch namespace (regular branch vs. its `dev/` counterpart). |
| [`CKli.HotZone.Plugin`](../CKli.HotZone.Plugin) (`HotZonePlugin`) | Computes the `HotGraph` (the dependency graph of solutions for a branch) and the `FixWorkflow` for the `fix build`/`fix publish` commands. |
| `RepositoryBuilderPlugin` (this assembly) | Factory/cache of per-Repo `RepoBuilder` instances that actually run `dotnet build/test/pack`. |
| [`CKli.ArtifactHandler.Plugin`](../CKli.ArtifactHandler.Plugin) (`ArtifactHandlerPlugin`) | Local NuGet feed and `Deployment/` asset handling (`RepoArtifactInfo`), and whether a version's artifacts are already fully available locally. |
| [`CKli.ShallowSolution.Plugin`](../CKli.ShallowSolution.Plugin) (`ShallowSolutionPlugin`) | `MutableSolution`/`PackageMapper`: rewrites `.csproj` package references and detects package update needs. |

`CKli.Publish.Plugin` is not a dependency of `CKli.Build.Plugin` - the relationship is inverted: it depends on
`BuildPlugin` and subscribes to its events, so `CKli.Build.Plugin` has no knowledge of, and no reference to, the publish
plugin.


## How

### `BuildPlugin`

```csharp
public sealed partial class BuildPlugin : PrimaryPluginBase
{
    public BuildPlugin( PrimaryPluginContext primaryContext,
                        VersionTagPlugin versionTags,
                        BranchModelPlugin branchModel,
                        HotZonePlugin hotZone,
                        RepositoryBuilderPlugin repoBuilder,
                        ArtifactHandlerPlugin artifactHandler,
                        ShallowSolutionPlugin solutionPlugin )
    ...
}
```

`BuildPlugin` is a `PrimaryPluginBase` (always instantiated) split across several partial-class files by concern:
`BuildPlugin.cs` (the `build`/`publish`/`*build`/`*publish` commands and the core build call), `BuildPlugin.Fix.cs`
(`fix build`/`fix publish`), `BuildPlugin.Rebuild.cs` (`maintenance rebuild ...`), `BuildPlugin.Issues.cs` (the
`World.Events.Issue` handler), and `BuildPlugin.RoadmapExecutor.cs` (the parallel build engine, a private nested class).
Its behavior is driven by command parameters and by the plugins it depends on, plus the one configuration attribute
below.

#### Configuration

The `<Build>` element of the World definition file carries two optional attributes. They are read - and their
`OnPluginSetAsync`/`PluginInfo` handling implemented - by `RepositoryBuilderPlugin`, which shares that element since
both types live in `CKli.Build.Plugin`:

```xml
<Build DeleteBeforeBuild="$StObjGen" ReleaseOnWindows="true" />
```

| Attribute | Default | What it does |
|---|---|---|
| `DeleteBeforeBuild` | *(empty)* | `;` separated list of git ignored files and folders that are deleted from a repository's working folder before it is built. See [`DeleteBeforeBuild`](#deletebeforebuild-not-reusing-what-a-previous-build-generated). |
| `ReleaseOnWindows` | `false` | When `true`, the versions that are built in Release are refused outside Windows. See [`ReleaseOnWindows`](#releaseonwindows-release-builds-run-on-windows). |

`DeleteBeforeBuild` is the only Standard Plugin attribute that is **not** a boolean. Like the others it is readable with
[`ckli plugin info`](../../CKli.Core/CKliCommands/README.md#plugin-info---skip-pull-stack---json) - which echoes the configured entries - and writable with
[`ckli plugin set DeleteBeforeBuild "$StObjGen"`](../../CKli.Core/CKliCommands/README.md#plugin-set-name-value) or
`ckli plugin unset DeleteBeforeBuild`, without editing the World definition file by hand. Entries are validated
before being written, so an entry that escapes the working folder cannot be persisted into a configuration that
would then fail every build.

It subscribes to one lifecycle event:

```csharp
World.Events.Issue += IssueRequested;
```

### Commands

All build-family commands share a common set of options (declared once as `const` strings and reused via
`[OptionName]`):

| Option | Meaning |
|---|---|
| `--branch,-b <name>` | Branch to consider. Defaults to the current HEAD (a `dev/` prefix is stripped); if multiple pivot Repos are selected and their checked-out branches differ, it must be specified explicitly. |
| `--max-dop <n>` (positional `maxDop`) | Maximal degree of parallelism for the build and, for `publish`/`*publish`, for the publication (see [the parallel publication](../CKli.Publish.Plugin/README.md#the-parallel-publication-step-3)). Defaults to 4. |
| `--regular` | Build regular exploratory/prerelease/stable versions instead of CI (`dev/` branch) versions. **The build commands are in CI by default**: this flag is what asks for the integrating, releasing mode. |
| `--ci.0` | Forces a CI version even when a *published* regular version is already available on the commit. It is not needed to switch a pending `local/` release to CI - a plain CI build rolls that one (see `RollingLocal` below). Exclusive with `--regular`, which asks for the opposite. |
| `skipTests` | `build` and `*build` only. Don't run tests even if they never ran locally on the commit (ignored - with a warning - for `--regular` builds). A publication has no `--skip-tests`: nothing is published untested (see [below](#ensuretestedasync-nothing-is-published-untested)). |
| `forceTests` | Run tests even if they already ran successfully on the commit. Mutually exclusive with `skipTests`. |
| `withTests` | `build` and `*build` only. Also run the tests of the repositories that are **not** built when they never ran on their current commit (all of them with `--force-tests`) - see [below](#build---with-tests-and-the-tests-column). Mutually exclusive with `skipTests`. A publication always behaves this way on what it publishes. |
| `--dry-run,-d` | Only compute and display the roadmap; no build/publish is performed (`OnRoadmapBuild` is still raised, with `Roadmap.DryRun == true`). |
| `all` | Consider all Repos of the World as pivots, not only the ones reachable from the current directory. |
| `--focus` | `build` only. The pivots' upstreams are built too, the pivots are built before anything else, the build stops once they are built (or at the first failure) - see [below](#build---focus-working-in-a-pivot-and-its-upstreams). CI only: exclusive with `--regular`. |
| `--continue` | `build --focus` only. Once the pivots and their upstreams are successfully built, goes on with the other builds (their consumers). |
| `--build-impacts <commit\|discard>` | `build` and `*build` only. What to do with the files that a build creates, modifies or deletes: they fail the build by default - see [below](#build-impacts-what-a-build-leaves-in-the-working-folder). |
| `--with-assets [values...]` | `build` and `*build` only. Runs the `Deployment/GenerateAssets.cs` scripts, which a `build` skips by default (a publication always runs them, without values). Without values every asset is generated, otherwise the values are given to the scripts after the version (no white space nor comma). The version tag records the request (`BuildContentInfo.AssetsNotGenerated`/`AssetsRequest`): a version that doesn't satisfy a request is built again (`MissingAssets`). CKli doesn't know what "everything" is: a request is compared to the recorded one, `--with-assets A` is satisfied by "everything" or by a request that contains `A`, and "everything" only by "everything". |
| `--json` | Writes a JSON document instead of the screen display (see [below](#the---json-document)). Also supported by `deps update`. |

| `[CommandPath]` | Method | Description |
|---|---|---|
| `build` | `BuildAsync` | Build-Test-Package and propagate packages from the current repositories to their consumers, keeping everything local (no publish). |
| `publish` | `PublishAsync` | Same as `build`, and publishes the produced artifacts on success. |
| `*build` | `StarBuildAsync` | "Upstream closure" build: also considers the *producers* of the current repositories (not just their consumers), propagating packages downstream, kept local. |
| `*publish` | `StarPublishAsync` | Same as `*build`, and publishes on success. |
| `fix build` | `FixBuildAsync` | Builds the current `FixWorkflow` into the local feed (see below). A fix has no CI line, so it is always a release build and takes no mode flag at all - the one place where the build family's CI default does not apply. |
| `fix publish` | `FixPublishAsync` | Builds and publishes the current `FixWorkflow`; on success the workflow is finished. |
| `maintenance rebuild old` | `RebuildOldAsync` | Walks each Repo's stable tags from the oldest up, force-rebuilding until one succeeds; tags failing commits `+invalid` (unless `warnOnly`). The rebuilt and `+invalid` tags are pushed by the next push (see [Issues](#issues-version-tag-housekeeping)). |
| `maintenance rebuild version` | `RebuildVersionAsync` | Force-rebuilds one specific version tag of the current repository (used to refresh a tag's recorded build content, e.g. to fix lightweight/unreadable tags). The rebuilt tag is pushed by the next push (see [Issues](#issues-version-tag-housekeeping)). |
| `deps update` | `DepsUpdateAsync` | Aligns the World's **external** package dependencies on the versions its World References publish - and, only with `--with-nuget`, on what its feeds offer for the identifiers no reference anchors (see below). |

`build`/`publish` and `*build`/`*publish` differ only in the `isPullBuild` flag passed down to roadmap computation
(`*` commands include upstream producers as pivots); `publish`/`*publish` additionally set `mustPublish: true`. All four
funnel into the same `DoCIAsync`/`DoNonCIAsync` → `ComputeAndDisplayRoadmap` → `DoRunAsync` pipeline described below.

**All four are in CI by default**: `DoCIAsync` is what runs when no mode flag is given, and only `--regular` selects
`DoNonCIAsync`. That is deliberate - the release path is the irreversible one (it integrates `dev/` into the base
branch, deletes the remote `dev/` and, for `publish`, creates the actual release), so it is the one that has to be
asked for by name. `--regular` and `--ci.0` are mutually exclusive and refused together
(`BuildPlugin.CheckReleaseAndCIForce`).

#### The `--json` document

With `--json` (see [the `--json` flag](../../CKli.Core/CKliCommands/README.md#the---json-flag)), the four commands
display nothing: the `JsonScreen`'s data is filled by the same code that displays.

- `roadmap` (`Roadmap.ToJson()`, set by `ComputeAndDisplayRoadmap`): the `branch`, the `ciBuildMode` (`CI`, `CIForce`
  or `Regular`), `isPullBuild`, `mustPublish`, `dryRun`, `focus`, the `publishableStatus`, the `buildCount` and the
  `solutions` in build order. A solution is the roadmap row: `repo`, `rank`, `isPivot`, `isPivotUpstream`,
  `currentVersion`, `mustBuild`, `buildNumber`, `targetVersion` (null when not built), `buildReasons` (the
  `MustBuildReason` flags), the `updates` counts (`upstreams`, `configuration`, `discrepancies`), `hasPendingUpdates`,
  `isOutOfFocus`, `testStatus` and `publishableStatus`.
- `builds` (`RoadmapExecutor.DisplayOutcome`): one outcome per build, in completion order: `repo`, `buildNumber`,
  `targetVersion`, `success`, `alreadyBuilt`, `produced` (`"Id@Version"`), `failedStep`, `logFile` and the build's
  warnings and errors in `messages`.
- `publish` (set by the Publish plugin's verdict): `canPublish`, `status` and the `gate`: `isValid`,
  `requiredPublications` (`repo`, `version`, `testStatus`), `alreadyPublishedAliens`, `discrepancies` (`consumer`,
  `required`, `producer`, `produced`), `solutionsToBuild`, `buildingAliens` and `missingArtifacts`.

`deps update --json` sets `deps` and `applied` instead of its report: `deps` is the `branch`, `narrow`, the
`upgradeCount` and `downgradeCount`, the `repos` (`repo`, `isPivot`, `needsBranch`, `upgrades`: `packageId`, `current`,
`target`, `isDowngrade`, `origin`) and every `target` (`packageId`, `version`, `state`, `origin`, `bound`): the blocked
packages are the `Conflict` ones, the held back ones are `OutOfBound`. `applied` is true once the upgrades are
committed. `--by-repo` doesn't apply.

### Build impacts: what a build leaves in the working folder

The **impacts** of a build are the files it creates, modifies or deletes in the working folder, the ignored files aside
(a test application whose generator rewrites its `package.json`, a missing `Deployment/.gitignore`...). After a build,
the working folder is reset: without a decision, these changes would silently vanish at each build, and the next build
would make them again. So **impacts fail the build**, with an error that lists them (`created:`, `modified:`,
`deleted:`) and says what to do:

| `--build-impacts` | The impacts |
|---|---|
| *(none)* | An error. The impacts are **left in the working folder**: commit them, ignore them with a `.gitignore` pattern, or use one of the values below. When the built commit is not the checked out one (it had to be checked out for the build), they are discarded, since the previous head is restored: the error says so. |
| `commit` | Amended to the built commit (`"Changes made by the build."`), which is then **built again**: the assemblies name the commit they are built from in their informational version, and the replaced commit would no longer exist. The version is tagged on the amended commit, and its build must have no impact (an error otherwise: the build is not reproducible). Amending keeps the commit depth, hence the version. The built commit must be the tip of the checked out branch and must not have been pushed: an error says so otherwise (and the impacts are left in the working folder). |
| `discard` | Erased by the reset that follows the build (with a warning that lists them): a one-off, while the `.gitignore` pattern is written. |

`publish`, `*publish` and `fix build`/`fix publish` have no option: what is published must be what is committed and
tagged, and a fix must not change the content of its `fix/` branch. `maintenance rebuild` and the version-tag issue
fixers discard the impacts: they reproduce versions that are already tagged. What to ignore is a human decision (a
pattern like `**/.yarn/unplugged`): nothing writes a `.gitignore` automatically.

### `build --focus`: working in a pivot and its upstreams

The development loop this is for: a developer works in a repository (the pivot) and modifies one of its upstreams at
the same time. Neither existing command fits it:

- a plain `build` **skips the upstreams**, even the modified one: `CodeChange` is a skippable reason, and a non-pivot is
  only built when something forces it (see [the out of scope solutions](#the-roadmap-computing-what-to-build));
- `*build` builds **everything that has a reason to build**, the repositories unrelated to the pivot included, and
  they compete with it for the `--max-dop` monitors.

`--focus` is in between, and it is four things:

1. **Scope.** The pivots' upstreams are not skippable: `canSkip` gains `!(focus && IsPivotUpstream)`, nothing else
   changes. The downstream propagation is not gated by `canSkip`, so a *sibling* - a repository that consumes a rebuilt
   upstream without being related to the pivot - is still rebuilt: every consumer of a rebuilt package is. The
   unrelated repositories with their own reasons to build are skipped, exactly as a plain `build` skips them.
2. **The pivots first, really.** The priority scheduling of [the executor](#building-the-roadmap-roadmapexecutor)
   becomes a barrier: no build outside the pivots and their upstreams starts before all of those have completed.
3. **Fail-fast.** The first failure cancels the run: the builds that did not start never do, a running one stops at
   its next step (build, test, pack), and the screen says *"Stopped after the first failure ('--focus'): k of N builds
   were not started."* A running `dotnet` process is **not** killed: `ProcessRunner.RunProcess` deliberately ignores
   its cancellation until .NET 11 brings a graceful termination, because a process-tree kill misses the detached
   children (the compiler server, shared with the concurrent builds) and can interrupt a write into the NuGet cache or
   the `$Local` feed.
4. **Stop after the focus.** Once the pivots and their upstreams are all built, the run stops as if it had failed: the
   builds held by the barrier (the consumers) never start, and the screen says *"Stopped after the focused builds
   ('--focus'): k of N builds were not started. Use '--continue' to build them."* The command nevertheless succeeds
   (`Roadmap.IsStoppedAfterFocus`), but the roadmap is not complete: the `"building/"` tags are not promoted - the
   next run completes them, exactly as after a failure. The `RoadmapBuild` event is raised all the same, with the
   solutions left out of the focus unbuilt (their `BuildResult` is null): the Publish plugin writes the
   [local profile](../CKli.Publish.Plugin/README.md#the-local-profile) of what has been built. When nothing is to
   be built in focus, nothing starts. The `--dry-run` roadmap says how many builds the focus stops before.
   **`--continue`** lifts this stop: the consumers are built once the focused builds have succeeded (the first failure
   still stops the run). It is refused without `--focus`.

After a successful `--focus --continue` build, the screen names the repositories that a `*build` would have built: *"'X-Other' is
out of focus and was not built. Run '*build' to complete the World."* (`BuildSolution.IsOutOfFocus`). **Nothing else
marks them**, and in particular the `"building/"` tags are promoted to `"local/"` as usual: the versions such a focused
build produces are complete - the pivots, their upstreams and all their consumers - and what is not "ready" is only
what it left out, whose reasons to build are still there for the next `*build` to find. Keeping `"building/"` tags as a
marker would have given that prefix a second meaning, been erased by the next idle run (which completes an
interrupted build in place), and blocked `publish` with a false *"unable to publish as at least one pending build
exist"*.

Two combinations are handled up front:

- **`--regular` is refused.** A non-CI build reads only the pivots from their `dev/` branch
  (`HotZonePlugin.GetHotGraph`), so the work in progress of an upstream would be invisible - precisely what `--focus`
  is about. `--ci.0` is fine.
- **Without pivots** (the World root, `--all`) every repository is in scope: `--focus` is ignored with a warning.

It is not on `*build`, where it would add nothing, nor on `publish`/`*publish`: a publication already needs every
build to succeed.

### The publication lock: one publisher at a time per World

`publish`, `*publish` and `fix publish` run under the World's `publish`
[distributed lock](../../CKli.Core/README.md#gitrepositorydistributedlock-a-mutex-shared-by-the-developers-of-a-stack)
— `BuildPlugin.UnderPublishLockAsync`, `{World}-publish` on the Stack remote. `build` and `*build` take nothing:
they produce `local/` versions and push nothing, so there is nothing to serialize.

**It is the same reference that `ckli world lock publish` takes** (its name is `World.PublishLockName`, and
`ckli world lts create` takes it too), which is what makes the two commands compose: a
developer can reserve the publication before starting, and `ckli world unlock publish` is what frees one that a
crash left behind. The lease is taken with `AcquireOrRenew`, so such a reservation — or a lease left by this
clone's own previous run — is renewed instead of being reported as held, and the lock is released when the command
ends however it was obtained: the publication it was reserving is over.

Three decisions worth keeping:

- **The lock covers the whole command, not the publication step.** The roadmap decides which versions are produced
  from what the remotes currently carry, so a lock taken after that decision would be protecting a decision
  already made on state somebody else has moved.
- **A publication starts by pulling the World, once the lock is held.** The Stack (`World.PullStackAsync`), where
  the profile is written, then every repository (`World.PullAsync`, what `ckli pull` does). A publication made on
  a stale Stack would take the profile version (the next free number of the day) that a teammate's publication
  already took, and its Stack could not be pushed. Any conflict fails the command and nothing is left in
  progress: `ckli pull --branch <branch>` handles it (its merge that conflicts is left in progress there). A remote Stack that changed this World's definition file or its plugins cannot
  be pulled under the running World either: that is an error that asks for a `ckli pull` first. `build` and
  `*build` never touch the remotes.
- **`--dry-run` takes no lock.** It publishes nothing; making the team wait for a preview would be a lock
  protecting nothing. It pulls like the real publication, so that its verdict is the one the publication would
  reach.
- **A lock held by somebody else is an error, never a wait.** The message names the holder, when they took it and
  when it frees itself. `ckli publish` is interactive: a silent wait of unknown length is worse than being told.

**The lease is 15 minutes (`BuildPlugin.PublishLeaseDuration`) and is renewed while the command runs.** That
duration is not a budget for the publication — a publication takes as long as its builds take. It answers the only
question a lease duration can answer: **how long a client that crashed keeps the rest of the team from
publishing.** The work is kept inside it by renewing, at two kinds of place:

| Where | How | On loss |
|---|---|---|
| `Roadmap.BuildAsync`, around `RoadmapExecutor.BuildAsync` | `Lease.KeepAliveWhileAsync` — the builds offer no checkpoint, so the lease is renewed *while* they run | Recorded (`IsLost`), reported once the builds are over. The builds themselves are local and harmless. |
| Each `fix publish` target, each release `PublishRoadmap.PublishAsync` sends | `Lease.KeepAlive` — a no-op until the lease is half over | Warned. A publication cannot be undone, so the remaining releases must still reach their feeds. |
| **Before the first artifact is pushed**, in `PublishPlugin.OnRoadmapBuildAsync` | `Lease.KeepAlive` | **Fails the command.** This is the gate. |

The gate is the point of the whole arrangement: the builds that just ran are local, pushing packages and version
tags is not, so the lock has to be proven still held exactly there and nowhere else is a hard stop justified.
`KeepAliveWhileAsync` may wrap the builds only because they work in the Repos and never touch the Stack
repository — a renewal commits to it and pushes it. See
[Keeping a lease alive](../../CKli.Core/README.md#keeping-a-lease-alive-keepalive-and-keepalivewhileasync).

### Events

| Event | Raised by | Payload | Purpose |
|---|---|---|---|
| `BuildPlugin.OnRoadmapBuilding` | Once a `Roadmap` is computed and displayed, **before any build** (not for `--dry-run`, which builds nothing) | `RoadmapBuildingEventArgs` (`Roadmap`, `ShouldPublish`, `RunTest`) | Lets a listener refuse a roadmap whose fate is known from the roadmap alone: `e.SetFailed()` stops the command with nothing built. A regular build integrates the `dev/` branches into their base branch before building them, so a refusal after the builds would leave them moved. `CKli.Publish.Plugin` refuses a closed publication gate here. |
| `BuildPlugin.OnRoadmapBuild` | After a `Roadmap` build succeeds, or immediately for `--dry-run` | `RoadmapBuildEventArgs` (`Roadmap`, `ShouldPublish`, `BuildDate`) | Lets a listener (typically `CKli.Publish.Plugin`) act on the outcome; `Roadmap.SolutionBuildCount` can be 0 (nothing needed building). Handlers call `e.SetFailed()` to fail the command. |
| `BuildPlugin.OnFixBuild` | After all targets of a `FixWorkflow` build succeed | `FixBuildEventArgs` (`FixWorkflow`, `Results`, `KeepBranchOnSuccessfulPublish`, `ShouldPublish`) | Same purpose for the `fix build`/`fix publish` pipeline. |
| `RepositoryBuilderPlugin.OnCoreBuild` | Right before `RepoBuilder` runs `dotnet build/test/pack` for one repository | `CoreBuildEventArgs` (`CommitBuildInfo`, `OutputPath`, `RunTest`, `Cancellation`, settable `OutputHook`) | Lets a handler short-circuit the actual build by setting `OutputHook` to a `BuildOutput` (whose packages folder should be the `OutputPath`). |

Both `RoadmapBuildEventArgs` and `FixBuildEventArgs` derive from `BuildBaseEventArgs`, which centralizes `ShouldPublish`,
a single `BuildDate` for the whole operation, and the `Success`/`SetFailed()` pair.

There is also a static test seam independent of events: `BuildPlugin.SetBuilderFunction(BuilderFunction?)` replaces the
delegate (`BuilderFunction`, default `RealBuildAsync`) that `CoreBuildAsync` calls to perform the actual build - mainly
used to inject a fake builder in tests, and it returns the previous function so callers can chain to the real one. The
function only builds, tests and packs the checked out commit and returns a `BuildOutput`: everything else is done by
`CoreBuildAsync`, so that it also runs under a fake builder.

### `deps update`: aligning the external dependencies

`build` propagates the packages the World *produces*. `deps update` (`BuildPlugin.DepsUpdate.cs` and
`UpgradeMap*.cs`) does the other half: it aligns what the World *consumes* from the outside.

For each package identifier the graph consumes externally
(`HotGraph.Solution.ExternalDependencies`), `UpgradeMap` resolves one target version from two sources, in
this order - and memoizes it, because the identifier set grows while reaching a reference or a feed is the
expensive part:

| Source | Rule |
|---|---|
| The World References' published profiles | A profile's `ProducedPackages` are the first candidates - they are why the reference exists - and win inside a profile, then its `DirectDependencies`, then its regular `TransitiveDependencies`. Two references disagreeing **blocks that package**, not the command. An `AmbiguousDependency` nobody anchors is warned about: with `--with-nuget` the feed will answer instead (and may disagree with that very reference), without it the identifier simply has no target. |
| The World's configured NuGet feeds, **only with `--with-nuget`** | The greatest version they offer. |

**Which published folder of a reference is read.** A `<Reference LTSName="@net8">` reads the referenced Stack's
`@net8/Published/`. A reference without `LTSName` reads its default World's `Published/`, except from a Long Term
Support World: there, the referenced Stack's `{this World's LTS name}/Published/` is read first when it exists, and
its default World's otherwise - the same rule `ckli clone` applies to choose the referenced World to clone. Both
reads are on the same repository and branch, so a missing index there can only mean a missing folder.

**The `<VersionTag><Packages>` configuration is not a source, it is a constraint.** It declares a
[`SVersionBound`](../CKli.VersionTag.Plugin/README.md#configuration) per package identifier - by name or through a
name holding `*` wildcards that covers a whole family - the range of versions this World accepts for it, and that
bound is applied on both ends of the resolution:

- It **caps what a source may propose**: a reference or a feed version outside the bound is refused
  (`TargetState.OutOfBound`, reported apart as "held back by the World `<Packages>` configuration" - a deliberate
  hold is worth seeing, not worth hiding). A feed lookup filters its candidates on the bound first, so
  `3.2.1[LockMajor]` tracks the greatest `3.x` and ignores a published `4.0.0` instead of blocking on it.
- It is an **invariant to restore**: a repository that references the identifier *outside* its bound is brought
  back to the bound's base version, even when no source offers anything at all (`TargetState.Bound`). This is
  what makes a bound a way to *drive* an update and not only to block one.

A `[Lock]`ed bound is the old pin: the only accepted version is the base one, so nothing can ever move the
identifier above it - and every repository below it is brought up to it.

The bound that applies to an identifier is the one of **the first `<Package>` that matches it** - the declaration
order is the priority, like the routes of a web router - and it is reported **with the `Name` that carries it**
("is not in the configured bound 8.0.0[LockMajor] of `<Package Name="Microsoft.AspNetCore.*" />`"): the reach of a
pattern is exactly what the package identifier alone doesn't show, and `--dry-run` is where it is meant to be
checked.

**The World References are the default source and the feeds are opt-in.** Without `--with-nuget` no feed is
queried at all - not even read from the `<ArtifactHandler>` configuration, since `GetConfiguredNuGetFeeds`
*writes* the default nuget.org feed into a World that configures none, and an analysis that will never query a
feed must not do that. An identifier no reference carries is then left alone rather than aligned on whatever a
feed happens to publish today: what a World consumes is decided by the Worlds it depends on, and pulling in the
outside world's latest is a deliberate, separate act. A World that has no `<Reference>` at all and doesn't pass
the flag is warned that nothing can anchor a target - it is a dead end, not a detail. `--prerelease` and
`--stable` only filter what a feed offers, so they are **refused** without `--with-nuget` rather than silently
ignored.

When the feeds do answer, there is no finer version filter than stable/not: `CSVersionKindFilter` rejects every
non-conformant version, so most third party prereleases (`2.0.0-rc.2.23479.6`) would never be seen. Plain SemVer
precedence applies - a root branch takes only `SVersion.IsStable`, a prerelease or exploratory branch takes
everything - and a CI version is never a target (the CI notion here lives in the References, not in a feed).

The report renders each participating repository with the very same row as a build roadmap - the pivot marker
and the linked, dirty-aware name - see [The repository row](#the-repository-row-one-rendering-two-commands).

**Who participates.** The pivots to start with, exactly as the build commands compute them. Then an upstream
that needs an upgrade joins: it will be rebuilt, and a repository we open a branch on and rebuild is a
first-class participant. Unless `--narrow`, the **downstreams** of an updated participant join too: `build`
already rebuilds every transitive downstream of anything it builds, so that wide set is exactly what the
build that follows would touch - the report shows the real blast radius rather than half of it.

**The World is required to be coherent, never made coherent.** `HotZonePlugin.CheckBasicPreconditions` first
(no dirty repository - `GitRepository.Commit` stages everything, so a commit would sweep uncommitted work in -
no version tag issue, no branch model issue), then a fetch, then a **refusal** when a branch is behind its
tracked remote ("run `ckli pull` first"). The fetch is what makes that check mean anything: the command is
online by design (it reads the References over http, and with `--with-nuget` queries every feed), so being
stale about our own repositories would be incoherent.

That fetch is `ckli fetch` applied to the whole World and it is parallelized the same way: an
`ActivityMonitorAsyncPool` bounded by `--max-dop` (unbounded by default), with
`ParallelErrorBehavior.SoftStop` - a repository is independent of the others here (a fetch moves remote
tracking references only, no branch and no file), and the first failure aborts the command anyway. Note that
this is *not* the whole online cost of the command: reading the World References' published profiles and
querying the feeds are still serial.

**What applying does**, per participant, upstreams first and all of it repo-local: `EnsureExists` - which
creates a missing branch at `HotBranch.GetStartCommit`, *the very commit whose content was analyzed* - then
`EnsureDevBranch`, a checkout of the `dev/` branch, `MutableSolution.UpdatePackages` with an **exact**
`PackageMapper` (only the version that repository really references is rewritten) and a commit naming what
moved. `Synchronize` is deliberately **not** called: a stale World has already been refused, so it has nothing
to do, and it is the only step that could move a tip away from what the report describes. That is what keeps
`--dry-run` and the write on the same content.

**The `"$configurator"` of a solution.** The root configuration file of a CK solution, `ckonf.jsonc` (or
`ckonf.json`, its former name: see
[`CKonfFile`](https://github.com/CK-Build/CK-Packaging-Abstractions/blob/stable/CK.Packaging.Abstractions/README.md#the-configuration-file-of-a-ck-solution)),
can name the catalog of the solution: a World and the version of one of its profiles, in its `"$configurator"` key
(`ConfiguratorKey`). When that World is a World Reference, `deps update` writes in a pivot's key the profile it
chose for the reference: in the commit of the package versions, or in its own commit ("chore: the "$configurator"
of ckonf.jsonc names the aligned profile.") when no package moves. Only the `Version` string changes, the comments
and the layout stay. A writer moves the file: a `ckonf.json` is rewritten as a `ckonf.jsonc`, the commit renames
it. A repository that has both files is refused: which one is right is unknown.

| Option | Meaning |
|---|---|
| `--branch,-b <name>` | As for the build commands. |
| `all` | Consider all the Repos as pivots. |
| `narrow` | Keep the update to the pivots and their upstreams: don't bring the downstreams of an updated repository in. |
| `noFetch` | Don't fetch first. The analysis is then only as fresh as the last fetch - and the divergence refusal cannot fire. |
| `--max-dop <n>` (positional `maxDop`) | Limits the parallelism of the fetch. Unbounded by default, exactly as for `ckli fetch`. Refused with `--no-fetch`: it would silently do nothing. |
| `ci` | Consider the **CI published profiles** of the World References. This is the only `--ci` left in the stack and it is unrelated to the build commands' mode (which is CI by default, `--regular` for the other one): nothing is built here, and the graph is always computed with `isCIBuild: false`. A published folder holds at most one alive CI profile per branch and it is newer than every non-CI publication of that branch, so the one that is there simply applies - there is no "is it superseded" question to answer. |
| `with-nuget` | Let the World's NuGet feeds answer the identifiers no World Reference anchors. Without it no feed is queried and the References are the only source. |
| `prerelease` / `stable` | Override the stable/not filter of the feeds. Mutually exclusive, and both require `--with-nuget`. |
| `allowDowngrade` | Apply the updates that move a version **down**. A World Reference may legitimately pin lower than what this World references - alignment is the point - but without this flag a map containing a downgrade reports and writes nothing. |
| `--by-repo` | Group the report by repository instead of by package. Display only - it changes nothing about what is computed or written. |
| `--dry-run,-d` | Only display the upgrades (and log the profiles that would be recorded). |

#### The recorded profiles and the upstream check

`deps update` chooses **one profile per World Reference** (the walk above) and, unless `--dry-run`, **records**
it in the World definition file: a `<Profile Branch="…" Version="…" />` child of the `<Reference>`, one per branch of
this World (`WorldReference.Profiles`, see the
[CKli.Core README](../../CKli.Core/README.md#profile--the-recorded-profile-of-a-reference-per-branch)).
`RecordReferenceProfiles` calls `WorldDefinitionFile.SetReferenceProfiles`, which saves the file and commits in
the Stack repository when something changes. It records even when nothing is upgraded: running `deps update`
again is how a World moves its recorded profile forward (an Engine fixed while the Model it consumes didn't
change). A reference whose profile cannot be read keeps its record. The branch key is
`BranchName.VersionBranchName` (empty for the root, `alpha`, `explo/{name}`), and closing a branch removes its
records (BranchModel plugin).

The record is a committed fact, like a lock file, and the versions can still drift from it (a hand edit,
`--narrow` or pivots that leave repositories behind, an unreachable reference). So `CheckUpstreamsAsync`
(`BuildPlugin.Upstreams.cs`) checks it **before any build**, right after the roadmap is computed:

- For each reference, the record of the built branch or, when it has none, of its closest parent that has one.
  A reference without a record is only logged (run `deps update` to record one).
- The recorded profile is read (`UpgradeMap.ReadRecordedProfileAsync`: same published folder as above, by
  version instead of "latest alive").
- What the World consumes is what the roadmap will build with: for a solution that builds, its external
  dependencies mapped by `Roadmap.PackageMapping`; for one that doesn't, the `Consumed` of its last build.
  Only the **direct** dependencies are known before a restore.
- Every consumed package that the recorded profile **produces** must be at the produced version. Otherwise
  it is a **mixed upstream**, reported with the repositories that disagree.
- For a regular run, the `"$configurator"` of a solution that designates the reference must name the recorded
  profile (`deps update` writes both, see above): otherwise it is an error. A repository that has both a
  `ckonf.jsonc` and a `ckonf.json` is an error too.

| Run | Mixed upstream, recorded CI profile | Unreadable recorded profile |
|---|---|---|
| `build --regular`, `publish --regular` (and their `--dry-run`) | Error: nothing is built, nothing is integrated. | Warning: not an upstream. |
| CI publication | Warning: not an upstream. | Warning: not an upstream. |
| CI build | Not checked. | Not checked. |

The profiles that agree become `Roadmap.UpstreamProfiles`: the Publish plugin writes them in the published
profile's `Upstreams`. The check runs in `DoNonCIAsync` and `DoCIAsync`, before `DoRunAsync` raises
`OnRoadmapBuilding`: that event is not raised for a `--dry-run`, and a `--dry-run` must report the drift too.

#### The report: by package, or `--by-repo`

The report answers "where is this package used, and what moves": one row per package with the version it moves
**to** and where that target comes from, then one row per version it moves **from** with the repositories that
are on it, greatest version first so the most behind come last.

```
Dependency upgrades of branch 'stable':
CK.CanaryPackage → 1.0.0  (NuGet)
    ▲ 0.9.0  X-Middle, X-Sample
    ▲ 0.8.0  X-Core
3 upgrade(s) of 1 package(s) in 3 repositories.
```

Four things this view does deliberately:

- **The arrow sits on the version group, not on the package.** A package has one target version but several
  source versions, and one of them can be above the target while another is below it - a single arrow on the
  package row would be wrong for one of them.
- **The origin is stated once.** `(NuGet)`, the anchoring reference or the configured bound is named once per
  package rather than on every row, so the full text fits.
- **The version column is as wide as the widest version of the whole report**, not of its own package, so the
  repository lists form one straight column down the report. A `TextBlock` trims its content, so that padding
  is a right margin and never trailing spaces.
- **No pivot marker, and the names are inline.** The grouping is about packages, not about where a repository
  sits in the graph. Each name keeps its link to the working folder (`Repo.ToLinkedNameRenderable`, the innermost
  part of the shared [repository row](#the-repository-row-one-rendering-two-commands)), and the branch creation
  note - a property of a repository, not of a package - is said once at the end instead of under every package
  that repository appears in.
- **The list of names is a `FlowContent`, not a row of cells.** A package that 60 repositories reference breaks
  into as many lines as the screen needs, each continuation line indented under the version column. It cannot be
  a `HorizontalContent`: those cells are columns sharing the width, so such a row does not fit any screen and
  every name ends up wrapped inside 10 columns (see `CKli.Core`'s README). Each name carries the comma that
  follows it as one cell, so a line never opens with a separator.

That a package has exactly **one** target version is what makes this grouping lossless: `Target.GetUpgrade`
answers either the resolved `Version` or the configured bound's `Base`, and both are package scoped.

`--by-repo` gives the other orientation - one row per repository, the build roadmap's row with its pivot marker,
then the upgrades it receives below it. It is the view to reach for when the question is "what happens to this
repository" rather than "where does this package move".


### The `Roadmap`: computing what to build

`Roadmap` (in `Roadmap.cs` + partials `Roadmap.BuildSolution.cs`, `Roadmap.BuildInfo.cs`, `Roadmap.BuildSolutionList.cs`,
`Roadmap.Mapping.cs`, `Roadmap.MustBuildReason.cs`) augments the `HotGraph` (and its `Solution`s) coming from
`CKli.HotZone.Plugin` with build decisions:

```csharp
var hotGraph = _hotZone.GetHotGraph( monitor, branchName, ciBuildMode != CIBuildMode.None, pivots );
var roadmap  = Roadmap.Create( monitor, _versionTag, _artifactHandler, hotGraph, isPullBuild, ciBuildMode, mustPublish, dryRun,
                               focus, stopAfterFocus: focus && !continueOnSuccess );
```

For every `HotGraph.Solution` (ordered topologically, `OrderedSolutions`), a `Roadmap.BuildSolution` is created and its
`Initialize` method decides `MustBuildReason` - a `[Flags]` enum:

| Reason | Meaning |
|---|---|
| `UpstreamBuild` | A direct upstream (producer) solution must itself be built. |
| `UpstreamVersion` | The last build consumed a package at a version that upstream builds have since changed. |
| `FakeVersion` / `DeprecatedVersion` | The last built version tag is a `+fake` or `+deprecated` marker - never "skippable". |
| `DependencyUpdate` | A package reference must move to a version coming from `<VersionTag>` plugin configuration or from cross-repo discrepancy resolution ("C"/"D" updates - "U" updates from already-built upstream packages are, by themselves, skippable). |
| `CodeChange` | The commit's own code changed since the last build (conventional-commit/version-tag driven). |
| `CI0` | `--ci.0` is used, there is no other reason to build, and the last version is a *published* non-CI build with no `ci.0` yet on this commit - forces a `ci.0` rebuild, opening a new version line above the published one. From another branch's version (the first build of a prerelease branch on a stable commit) the version cannot be a `ci.0`, which is always on the branch of its base: it gets its own commit, becomes a `ci.1`, and the roadmap displays `(CI0+branch)`. |
| `RollingLocal` | A CI build is done (the default mode is enough), there is no other reason to build, and the last version is a regular build still pending as a `local/`/`building/` release - the CI version takes its place on the same commit. |
| `MissingAssets` | The last version didn't generate the requested assets of its `Deployment/GenerateAssets.cs` (built without `--with-assets`, or with other values). Not skippable for a publication (it requires every asset), skippable for a `build --with-assets` (a solution out of the pivots' scope is not built for this). |

No reason comes from the `#:package` directives of `Deployment/GenerateAssets.cs` (`GitSolutionContent.ScriptConsumed`): a
build of the solution that produces one of them doesn't build the script's solution. When that solution is built for
another reason, the script is upgraded with the projects (`UpdateDependenciesAndCommit`), and `HasScriptUpdates` tells
the target version computation that this adds a commit (the CI number depends on it). The `//ck-package` directives of
the same script are first class (`GitSolutionContent.Consumed`): they give the reasons of a `<PackageReference>`.
`dotnet package list` doesn't see them: every build (`CheckedOutBuildAsync`, so the fake harness too) adds them to the
`BuildContentInfo.Consumed` of its version tag.

`CI0` and `RollingLocal` are the two halves of "the commit already carries a version, build it in CI anyway", split
on whether that version is published. Both are guarded by `buildReason == None`, so each can only ever be the *sole*
reason to build.

**Why `RollingLocal` needs no flag.** A pending `local/` release is unpublished by construction: nothing consumed it,
so there is no version line to protect. `TagCommit.CanBearVersion` already sanctions exactly this - its "rolling local
build" case (`IsBuildingOrLocal && Version.BranchName == version.BranchName`) lets the CI version take the commit, and
`ApplyReleaseBuildTag` destroys the old one through `DestroyLocalReleases`. `RollingLocal` is what exercises that
permission from a plain CI build: without a reason to build, a commit carrying a pending release would answer
*"There is nothing to build"*, and a developer who ran a `ckli build --regular` by mistake would be stuck with its
version. Destroying the pending release is a side effect the user did not name, so the
roadmap `monitor.Warn`s it - only when `RollingLocal` is the sole reason, since superseding a `local/` release while
building for any other reason is the ordinary rolling local build and needs no warning.

A *published* version is the opposite case: it cannot be reclaimed, `--ci.0` opens `vX.Y.(Z+1)--ci.0` above it and
leaves the published tag alone. When a plain CI roadmap comes out empty and some commits are in that situation,
the summary names the option: *"(Use '--ci.0' to build a CI version from the N repositories that already carry a
released version.)"* (`BuildSolution.IsCIForceCandidate` feeds `RStats.ciForceCandidateCount`).

When `MustBuildReason.None`, the build is skipped and the `BuildSolution.BuildInfo.TargetVersion` is simply the last
built version (so downstream solutions still see a consistent version). Otherwise `BuildInfo.TargetVersion` is computed
via `TagCommitTree.ComputeTargetVersion` and stamped with a `"building/"` prefix pending a successful build. Either way
it is the version the solution will produce once the roadmap is done, exposed as `BuildSolution.TargetVersion`; since
`SVersion` equality ignores the `"building/"` prefix, it compares directly with the versions recorded by consumers.

Every solution of an initialized roadmap has a `BuildInfo`: `Initialize` sets one on each of them (the field is only
null while that initialization runs).

A solution can also be entirely **out of scope**: with `*build`/`*publish` pivots include upstream producers
(`isPullBuild: true`); with plain `build`/`publish`, a non-pivot solution whose only reason to build would be a
skippable one (`CodeChange`/`DependencyUpdate`("U")/`CI0`/`RollingLocal`) is left un-built - this is the only place the "star" vs
non-star distinction actually changes the outcome (`canSkip` in `BuildSolution.Initialize`). Skipping therefore only
ever happens in the non-star, has-pivots case: `*build`/`*publish` and a stack-root/`--all` roadmap (where no solution
is a pivot) never skip anything. [`build --focus`](#build---focus-working-in-a-pivot-and-its-upstreams) narrows it: the
pivots' upstreams are not skippable either.

A skipped solution can be left holding **pending "U" updates**: its sources reference packages produced by this World
in versions that have been superseded. This is not an error - since the solution is not built, nothing it produces
enters the build - so it is warned about, kept on its `BuildInfo` (`UUpdates`, surfaced as
`BuildSolution.HasPendingUpdates`) and rendered on its row. The misalignment survives the build and is only resolved by
building that solution, at which point the same "U" update becomes a `MustBuildReason.DependencyUpdate`. "C" and "D"
updates always trigger a build, so only "U" ones can be left pending.

`Roadmap.Create` loops `Initialize` + `HotGraph.ConsiderBuildImpact` until stable (`hasChanged == false`): considering
that a solution must build can itself change the graph (e.g. surface additional `dev/` solutions), so the roadmap is
recomputed until no new build requirement appears.

`Roadmap.PackageMapping` (`Roadmap.Mapping`, `IPackageMapping`) is what the actual build uses to rewrite `.csproj`
references: for packages produced inside the World it resolves to the roadmap's own target/last-built versions; for
everything else it falls back to `HotGraph.PackageUpdater`'s World-configured and discrepancy mappings. Its
`GetMappingType` mirrors that same branching, and that is what keeps the build silent about the references it
deliberately leaves alone — see
[`PackageMappingType`](../CKli.ShallowSolution.Plugin/README.md#package-mappings-ipackagemapping-packagemapper-brutalpackagemapper-packagebounds).

`Roadmap.PublishableStatus` / `BuildSolution.PublishableStatus` (`None` < `AlreadyPublished` < `PublishRequired` <
`Build` < `IndirectPublishRequired` < `BuildingPending`, in that numeric/severity order) summarize, across all
solutions, what publishing the roadmap would mean or why it can't be done yet (e.g. `BuildingPending` when an upstream's
last build failed). `None` is the value before `ConcludeInitialization` ran: every solution of an initialized roadmap
has a greater one.

Whether the roadmap may actually be published is decided beyond this status, by
[`CKli.Publish.Plugin`](../CKli.Publish.Plugin)'s publication gate, which checks that the profile of packages the
publication would leave on the branch is coherent.


### The repository row: one rendering, two commands

`build` and `deps update` render a repository the same way, because they render it with the same code rather
than with two implementations that agree today:

| Piece | Where it lives | What it says |
|---|---|---|
| The pivot marker | `HotGraph.Solution.ToPivotPrefixRenderable` (`CKli.HotZone.Plugin`) | How the repository relates to the [pivots](#the-roadmap-computing-what-to-build). |
| The name | `Repo.ToNameRenderable` (`CKli.Core`) | The `DisplayPath`, linked to the working folder, preceded by `✱` when the repository is dirty. Its inner half, `Repo.ToInlineNameRenderable`, is the same without the alignment gutter, for inline lists of repositories. |

A roadmap row adds the [tests column](#build---with-tests-and-the-tests-column) between the two.

The marker has nine cases, all exactly **3 columns wide** - so a column of them aligns with no table layout
involved - and it is displayed only when `HotGraph.HasPivots` is true. When it is false every repository is
(or is not) a pivot, so the three flags are all false and the whole column is dropped rather than marking
every row: that is why `--all` (where every repository is a pivot) shows no marker at all.

| Marker | Meaning |
|---|---|
| `⊙` | A pivot, with nothing of the graph on either side of it. |
| `→⊙` | A pivot that has pivots upstream (it produces for them). |
| `⊙→` | A pivot that has pivots downstream (they consume from it). |
| `→⊙→` | A pivot with pivots on both sides. |
| `·` / `→·` / `·→` / `→·→` | The same four, for a repository that is **not** a pivot but participates. |
| *(blank)* | Neither a pivot nor related to one. |

The name's colour is the shared `Repo.ToNameRenderable( screen, willBeWritten )` convention, not a per command
choice: **green means the command is going to write to this repository** - built, for a roadmap; updated, for
`deps update`, which only ever lists repositories it will write to. Gray is a repository that is only shown for
context, and a dirty repository takes the red of the same pair. (`deps update` refuses a World with any dirty
repository up front, so its `✱` branch is correct but unreachable.)

### Building the roadmap: `RoadmapExecutor`

`BuildPlugin.RoadmapExecutor` (nested in `BuildPlugin.RoadmapExecutor.cs`) drives the actual builds once a roadmap has
been computed and is not a dry-run:

- **Single solution** (`Roadmap.SolutionBuildCount == 1`): built directly, no channel/monitor-pool machinery.
- **Multiple solutions**: each `BuildSolution` that must build has a `Roadmap.BuildInfo.BuildAsync(executor)` task that
  first awaits its own `DirectRequirements`' and `ScriptRequirements`' build tasks (recursively, memoized via a
  `Lock`-guarded `_buildTask`) and
  only then calls `RoadmapExecutor.ParallelBuildAsync`, so the dependency order is enforced by the task graph itself
  rather than by an explicit scheduler loop.
- Parallelism is bounded by `--max-dop` through a hand-written **`IActivityMonitor` pool**: an unbounded `Channel<object>`
  carries `MonitorRequest`s (asking to acquire a monitor) and results; a single `RunLoopAsync` consumer hands out
  monitors up to `maxDop`, queueing extra requests until one is released. Each acquired monitor is a
  fresh `ActivityMonitor` up to `maxDop` instances, reused across builds. This exists so N repositories can build
  concurrently while each gets its own log scope, without spawning unbounded loggers.
- **The pivots are served first.** The waiting requests are a priority queue: the pivots and their upstreams, then
  the pivots' downstreams, then the others, ties broken by arrival order. The loop handles every message already in
  the channel before handing out a monitor, so the builds that are ready at the same time really compete. This is a
  scheduling order only: `OrderedSolutions` stays the topological order, and a pivot still waits for its own
  upstreams. Without pivots (`--all`, a stack root) every build is in the first class and the order is the arrival
  one. The `Building roadmap n°k/N` log counts the builds as they start, so `k` is not the `BuildNumber`.
- **Under `--focus`** the first class is a barrier (the other requests stay queued until its last build completed; it
  cannot deadlock, since that class is closed upward) and the first failure cancels the executor's own
  `CancellationTokenSource`, linked to the caller's. Without `--continue`, the success of the last build of the first
  class cancels it too when other builds remain (`IsStoppedAfterFocus`). The requests queued at that moment still get a monitor, since
  their task has to complete, but they end at once without logging a start. See
  [`build --focus`](#build---focus-working-in-a-pivot-and-its-upstreams).
- **Each build displays its outcome as one row** (`DisplayOutcome`), as soon as it completes: the repository
  (`Repo.ToInlineNameRenderable`: linked, with its `✱` dirty marker), the target `⏚/vX` and either the number of
  produced packages (`built: 3 packages.`, or `already built:` for a skipped build) or the failure, followed by the
  warnings and errors of that build:
  ```
   i  Core/Basic/CK-Monitoring ⏚/v27.1.0-mike.0.ci.3 built: 2 packages.
   E  ✱ Misc/CK-Mailer ⏚/v14.0.0-juliet.0.ci.8 dotnet build failed.
  ```
  The failure is the `RepoBuilder` step that failed (`dotnet build`, `dotnet test`, `dotnet pack` or
  `GenerateAssets.cs`), read from the
  tag of the error that concludes it (`RepoBuilder.GetFailedStep`): that error names the repository for the other
  commands that build (`fix build`, `issue --fix`, the rebuilds), the row doesn't repeat it. Any other failure is
  `build failed.` with its errors below.
  A failed step also says why and where to read more:
  ```
   E  Samples/CKt-Sample-Monitoring ⏚/v0.0.0 dotnet build failed.
       E  CKt.Sample.Monitoring\Bug.cs(1,2): error CS1001: Identifier expected
          CKt.Sample.Monitoring\Bug.cs(1,32): error CS1002: ; expected
          Log file: C:\...\Logs\Text\T-2026-11-19 12h49.21.7430457.log
  ```
  - `RepoBuilder` captures the output of the process and, on failure, logs an error with its first
    `MaxExcerptLines` meaningful lines (`LogFailureExcerpt`): the `error XX0000:` lines, without MSBuild's
    end-of-build duplicates, the ` [project]` suffix and the repository prefix; for `dotnet test`, the `Failed <test>`
    lines with their `Error Message:`.
  - `Deployment/GenerateAssets.cs` runs any code (CK.AppDeployment runs `dotnet publish`): when its output has no
    such line (an unhandled exception), its last `MaxExcerptLines` non empty lines are logged instead.
  - The concluding error (`LogStepFailure`) first closes the current text log file
    (`CKliRootEnv.CloseCurrentTextLogFile`) and names it on a `Log file: ` line (`RepoBuilder.GetLogFilePath`).
    Closing it is what gives the exact path, and it gives the final one: an open log file is `.log.tmp` and is renamed
    when closed. The file contains the whole output of the failed step and can be opened right away. The cost:
    the run's log is split in several files (`ckli log` opens the last one).
  - The row displays that path last, as a hyperlink (clickable in an ANSI terminal).
  The build's monitor (a pool monitor, or the command's one for a single build) carries the
  `ScreenType.NoScreenTag` while it builds and its warnings and errors are collected (`CollectEntries`): the
  screen logger doesn't echo them on their own, the row displays them. This holds for every failure, wherever it
  comes from (branch, dependency update, `RepoBuilder`, a fake build). A build stopped by `--focus` or the
  cancellation, which fails without an error, displays nothing, and so does a build that never starts because one
  of its requirements failed.
- **The rows come in the roadmap order** (the `BuildNumber`), not in the completion order: a completed build's row
  waits until every previous build is done, so the output is deterministic and matches the roadmap above it. A
  build that never starts tells the run loop so (`OnRequirementFailed` writes its `Roadmap.BuildInfo` to the
  channel): the following rows don't wait for it. This cannot block, since the requirements of a build have lower
  `BuildNumber`s; the price is that a slow build holds back the rows of the builds that complete after it.
- Per-solution build (`DoBuildAsync`) does, for the target repo: ensure/checkout the right branch (`dev/` for CI builds,
  or integrate `dev/` into the regular branch first for non-CI builds), handle a possible version-tag clash on the same
  commit (creates an empty commit when needed so the new version has its own commit), rewrite package references via
  `MutableSolution`/`PackageMapper` and commit ("Updated dependencies." with `AmendIfPossibleAndPrependPreviousMessage`
  when a merge commit already carries the change), then delegate to `BuildPlugin.CoreBuildAsync`.
- On overall success, every built `Roadmap.BuildInfo.CommitBuilding()` promotes its `"building/"` version tag to
  `"local/"` (or, for un-built solutions, promotes an already-`"building/"` last-build tag the same way) - see
  `BuildResult.CommitBuilding()`.
- **That promotion is all-or-nothing across the roadmap**, which is what makes an interrupted build recognizable:
  when a later solution fails, the ones already built keep the `"building/vX"` they wrote. That tag is the useful
  record - it says where a build was attempted and did not complete - and it is *one* tag, because
  `CommitBuildInfo.ApplyReleaseBuildTag` drops the same-version tag under the other unpublished prefix as it
  writes its own (`"building/"` and `"local/"` are two states of one tag, and a version is borne by a single
  commit). It removes the **tag** only, never through `DestroyLocalRelease`, which would also purge the packages
  `PublishToNuGetLocalFeed` has just written for that very version.
- A later roadmap completes it in place: the promotion loop walks every `OrderedSolutions` entry, not only the
  ones it rebuilt. `Roadmap.BuildAsync` does the same normalization on its **nothing-to-build** early return,
  which does not reach the executor at all - otherwise a stranded `"building/"` tag would survive every
  subsequent idle run while still being counted as publishable. `Plugins.Tests/PartialBuildFailureTests` pins
  both paths.
- Before returning, `Roadmap.BuildAsync` refuses to start at all if any involved Repo's working folder is dirty.

### Core build: `CoreBuildAsync` → `RepoBuilder`

`BuildPlugin.CoreBuildAsync` is the single entry point used by the roadmap executor, the `fix` pipeline, the
`maintenance rebuild` commands, and the version-tag issue fixers. Its first statement is
`RepositoryBuilderPlugin.CheckReleaseOS`: a version that [`ReleaseOnWindows`](#releaseonwindows-release-builds-run-on-windows)
refuses on this machine is not built. Then it:

1. Resolves the per-Repo `RepoBuilder` from `RepositoryBuilderPlugin`.
2. Decides whether tests must run (`RepoBuilder.HasTestRun`, a persisted cache keyed by commit tree SHA, unless
   `runTest` was forced by the caller).
3. Unless `forceRebuild`, checks whether the target version's tag already exists with all its artifacts locally
   available (`ArtifactHandlerPlugin.HasAllArtifacts`) - if so and tests don't need to (re)run, the build is skipped and
   a `BuildResult` with `SkippedBuild: true` is returned immediately ("Useless build ... skipped").
4. Obtains a `CommitBuildInfo` (`VersionTagInfo.TryGetCommitBuildInfo`).
5. Checks out the build commit (detached HEAD) if the working tree isn't already on it (a clean working folder is
   required otherwise).
6. Calls `RepositoryBuilderPlugin.DeleteBeforeBuild` (see below), then the injected `BuilderFunction`
   (`RealBuildAsync` by default) that returns a `BuildOutput`: the consumed and transitive packages, the temporary
   folder of the produced packages, the published deployment assets.
7. Handles the [impacts](#build-impacts-what-a-build-leaves-in-the-working-folder) of the build: an error, a discard,
   or an amended commit that goes back to step 6.
8. Hard-resets the working folder (untracked files and empty folders included), publishes the produced packages to
   the local NuGet feed (`RepoArtifactInfo.PublishToNuGetLocalFeed`) and applies the release build tag
   (`CommitBuildInfo.ApplyReleaseBuildTag`) to produce the final `BuildResult`. When the tests ran, the built commit (the
   amended one after a `--build-impacts commit`) is recorded in the test-run cache (`RepoBuilder.SetTestRun`): only
   now, so that a build that failed, on its impacts for instance, runs its tests again (they may be what changes the
   working folder). A `BuilderFunction` never records it.
9. Whatever happened, deletes the packages folder, resets the working folder and restores the original head. The
   exception is a build that fails on its impacts while the built commit is the checked out one: the working folder
   keeps them, so that they can be committed or ignored.

#### `DeleteBeforeBuild`: not reusing what a previous build generated

A repository can hold generated code that is compiled with it - `$StObjGen/G0.cs` at the root of every project using
the CKomposable code generation, for instance - produced either by a previous run of its own tests or by the build of
another project of the same solution. It is git ignored, so a fresh CI clone never has it, but a developer machine
does, and nothing else removes it: the hard reset done after a build uses `deleteIgnored: false` on purpose (see
`GitRepository.ResetHard`, whose doc explains the cost of enumerating ignored entries such as a `node_modules`).

`<Build DeleteBeforeBuild="$StObjGen" />` names what must go. Entries follow the `.gitignore` rule - no `/` matches at
any depth, a `/` anchors the entry at the working folder, and the name part accepts the `*` and `?` wildcards - and a
single entry covers both files and folders. Folders are deleted rather than emptied: that is exactly what a fresh clone
looks like, and the post-build reset removes empty folders anyway.

**Only git ignored content can be deleted.** A build must produce the artifacts of the commit that it tags, so deleting
tracked content would build something else - and the hard reset afterwards would restore the file and hide it. An entry
matching non ignored content fails the build with an error naming it.

This runs in `CoreBuildAsync` rather than in `RepoBuilder.BuildAsync` because it is a property of the build itself, not
of the `BuilderFunction` that happens to be installed: `CKli.Build.Plugin.Testing` replaces that function wholesale, so
a hook inside `RepoBuilder` would never run under the fake harness (nor under a specialized `RepoBuilder`).

`RealBuildAsync` calls `RepoBuilder.BuildAsync`.

`RepoBuilder` (`RepoBuilder/RepoBuilder.cs`, a `RepoInfo` created and cached per-Repo by `RepositoryBuilderPlugin : PrimaryRepoPlugin<RepoBuilder>`) does the concrete work:

1. Adds the World's local NuGet feed (and any artifact-handler-configured feeds) to `nuget.config`, working around a
   `PackageSourceMapping`/local-feed NuGet issue.
2. Raises `RepositoryBuilderPlugin.OnCoreBuild` - if a handler sets `CoreBuildEventArgs.OutputHook`, the real
   build/test/pack steps are skipped entirely and that output is used.
3. Otherwise calls `DotNetBuildTestPack` (`protected virtual`, overridable by a specialized `RepoBuilder`): `dotnet
   build` (with `/p:Version`, `/p:InformationalVersion`, `/p:FileVersion`, `ContinuousIntegrationBuild=true`), optionally
   `dotnet test`, then `dotnet pack` to a temporary output folder, and reads the consumed packages.
4. On success: runs the `Deployment/GenerateAssets.cs` convention if present and requested (`withAssets` is not null:
   `dotnet run GenerateAssets.cs -- {version} {values...}` and `ArtifactHandlerPlugin`'s asset publishing; a skipped
   script sets `BuildOutput.AssetsNotGenerated`) **with the local feed**: its `#:package` may be a version that only the
   local feed has. Then restores the original `nuget.config` (its modification is not an impact of the build) and
   returns the `BuildOutput`. The working folder is left as the build left it: `CoreBuildAsync` reads its impacts, then
   resets it.

`RepoBuilder.HasTestRun`/the successful-test cache is backed by `LocalStringCache` (`RepoBuilder/LocalStringCache.cs`): a
trivial newline-delimited set of keys persisted under the World's `$Local` folder (`TestRun.Sha.txt`), shared by every
Repo of the World, with no eviction/housekeeping - it exists purely to let `skipTests`-by-default behavior survive
across CKli invocations on the same machine. `ckli world lts create` **moves** it to the new LTS World's
`$Local/@ltsName/` folder (a creation step of `RepositoryBuilderPlugin`'s `CreateLTS` handler): the LTS World is the
one that keeps the code those tests ran on.

#### `ReleaseOnWindows`: Release builds run on Windows

A World can hold projects that target Windows (WPF, Windows Forms). Outside Windows they only compile with the MSBuild
property `EnableWindowsTargeting`, and nothing guarantees that the package such a build produces is the one a Windows
build produces. `<Build ReleaseOnWindows="true" />` states that the versions that count are built on Windows: outside
Windows, no command produces them. CKli knows nothing of `EnableWindowsTargeting`: the property is set in the project
files.

`RepositoryBuilderPlugin.CheckReleaseOS` refuses a version when the attribute is `true`, the version is built in
Release (`CommitBuildInfo.IsReleaseConfiguration`) and the system is not Windows:

| Version | Configuration | Outside Windows |
|---|---|---|
| CI | Debug | built |
| `alpha` to `quebec` prerelease | Debug | built |
| exploratory, `romeo` to `zulu` prerelease, stable | Release | refused |

Every package is produced by `CoreBuildAsync`: the check is its first statement, before the "Useless build ...
skipped" shortcut that returns packages that are already built. Three callers check earlier, because a refusal inside
`CoreBuildAsync` would come too late for them:

- **`ComputeAndDisplayRoadmap`** (`build`, `publish`, `*build`, `*publish`, `--dry-run` included): a regular build
  integrates the `dev/` branches and commits before the core build. The versions checked are the ones the roadmap
  builds and, when it publishes, the already built version of each solution that it has to publish: the core build
  is never called for these.
- **`DoBuildFixAsync`** (`fix build`, `fix publish`), before the first target: building a target starts by checking
  out its `fix/` branch and may commit it.
- **`RebuildOldAsync`** (`maintenance rebuild old`): a core build that returns nothing tags the release `+invalid`.

`RepoBuilder.TestAsync` (see [`EnsureTestedAsync`](#ensuretestedasync-nothing-is-published-untested)) is not
concerned: it builds a release again to run its tests and produces no package.

`ckli plugin set` only writes `true` or `false`. With a World definition file edited by hand with another value, the
check fails for every version, on every system, with an error that names the value: nothing is built or sent until
it is fixed. The constructor keeps the raw text (it never throws), and a typo doesn't switch the protection off.

What the check cannot see: a Release package that was built outside Windows before the attribute was set (or by a
CKli that ignores it) is still in the local feed, and an indirect publication can send it with the closure of
another release. When the attribute is set on a World, no "local/" release that is not a CI one should remain in
its clones outside Windows.

A CKli that doesn't know the attribute ignores it: a World that sets it also sets `MinCKliVersion`, on the root
element of its definition file, to the first CKli version that implements it.

#### `EnsureTestedAsync`: nothing is published untested

`CoreBuildAsync` only tests what a roadmap **builds**. A `publish` that follows a `build --skip-tests` has nothing to
build ("No repositories need to be built"): it would publish releases whose tests never ran. So before publishing
anything, `PublishPlugin.OnRoadmapBuildAsync` calls `BuildPlugin.EnsureTestedAsync` on the releases the publication
carries but the roadmap did not build: the direct `PublishRequired` ones and the `Gate.RequiredPublications` from other
branches. The ones this roadmap built have already run their tests, so they are not tested again, even with
`--force-tests`.

- A release whose content is not in the test-run cache (all of them with `--force-tests`) is checked out, built and
  tested by the injected `TestFunction` (`RealTestAsync` → `RepoBuilder.TestAsync`: `nuget.config`, `OnCoreBuild`,
  then `DotNetBuildTest`, which is `DotNetBuildTestPack` without the pack). There's no pack, no `GenerateAssets` and
  no tag: the release's artifacts already exist and are not touched. Its content is then recorded with `SetTestRun`.
  What the tests change in the working folder is only reported (the release can't change anymore), then reset.
- Repositories are tested in parallel (`--max-dop`), the releases of one repository one after the other, while the
  publication lease is kept alive. A failure stops the publication before anything is pushed.
- A publication has no `--skip-tests`: this step always runs. The roadmap's tests column shows the direct releases
  it tests (`T`) and the "Also publishing ... from parent branches" list of the gate shows the same glyph in front
  of each required release.
- The fake harness installs `FakeTestAsync` (`BuildPlugin.SetTestFunction`). `FakeBuildRepo.FailTests` fails the fake
  tests (of a build or of a publication), and `FakeBuildRepo.TestRunCount` counts them
  (`Plugins.Tests/PublishTestRunTests`).

#### `build --with-tests` and the tests column

`CoreBuildAsync` only tests what a roadmap builds, so after a `build --skip-tests` a plain `build` (that has
nothing to build) leaves the skipped tests unrun. `--with-tests` makes `build`/`*build` call the same
`EnsureTestedAsync` on the roadmap's solutions that are not built and whose current commit (the last build's
`TagCommit`) never ran its tests - on all of them with `--force-tests`. This runs once the builds succeeded (or once
a `--focus` stopped after its focus, restricted to the pivots and their upstreams). A publication never needs it: it
tests what it publishes on its own (above).

Every roadmap row has a one-character **tests column** (`Roadmap.BuildSolution.TestStatus`, computed by
`Roadmap.Create` once the `PublishableStatus` are known, rendered by `TestStatusExtensions.ToRenderable`):

| Glyph | `TestStatus` | Meaning |
|---|---|---|
| `T` (black on cyan) | `WillTest` | This command runs the tests: a built row whose content has never been tested (any built row with `--force-tests`), a row that is not built but in the scope of `--with-tests` (a publication: the `PublishRequired` rows) and never tested, or any such row with `--force-tests`. |
| `✓` | `Tested` | Already tested: a row that is not built, or a built row whose build doesn't change the content (see below). |
| `?` | `Untested` | Not built, never tested, and this command doesn't test it. Outside of a publication, the roadmap's summary suggests `--with-tests`. |
| `✗` | `Skipped` | Built with `--skip-tests`: the new version is untested. |

A built row is `✓` when the content it builds is in the test-run cache: its build reasons contain no
`UpstreamBuild`, `UpstreamVersion` nor `DependencyUpdate` (a `CodeChange` only, typically after a CI build that ran
the tests), so the build commits nothing but an empty commit a version may require, and the tree it builds has been
tested. That tree is computed the way `RoadmapExecutor.EnsureAndCheckoutBranch` will obtain it
(`BuildSolution.GetBuildTree`): the `dev/` branch's tip for a CI build and, for a regular build, the result of the
integration of the `dev/` branch, that `GitRepository.PredictMerge` (`CKli.Core`) computes without merging
anything - with the very decision `GitRepository.MergeBranchContent` applies (`GitRepository.GetMergeKind`). `CoreBuildAsync` then finds
the same tree in the cache and skips the tests.
`Plugins.Tests/BuildWithTestsTests` covers the column and the option.

### `fix build` / `fix publish`: the Fix Workflow

`BuildPlugin.Fix.cs` builds a `FixWorkflow` (owned by `CKli.HotZone.Plugin`, loaded via `FixWorkflow.Load(monitor, World,
out workflow)`) - a sequence of specific past versions, in specific repositories, that must be rebuilt with corrected
code without changing their public package surface ("fixing" a release rather than releasing a new one). Unlike the
roadmap executor, targets are built **sequentially**, in `workflow.Targets` order, stopping at the first failure:

- Each target's branch is checked out at the depth of the commit being fixed (`CheckoutFixTargetBranch`), package
  references are updated using a **`FixPackageMapper`** (`IPackageMapping`) instead of the roadmap's `Mapping` - it
  tolerates being asked for a version one patch below what it has a mapping for, since a fix workflow patches an older
  release rather than the current head.
- Extensive clash handling deals with a commit that already carries a CI or local version tag (a leftover from the
  removed CI fix build, for instance): destroying a still-local CI build so it can be superseded, or creating an empty commit to
  carry a new version over an already-published one - see the in-code comments in `BuildOneFixTargetAsync` for the full
  "aggressive / gentle / gentle synthesis" reasoning.
- After a successful build, the produced package identifiers are compared against the version being fixed
  (`toFix.BuildContentInfo.Produced`) and the fix is **rejected** if they differ - a fix must not change what a
  repository produces.
- On success for every target, `"building/"` tags are committed to `"local/"` and `OnFixBuild` is raised; `fix publish`
  additionally requests publication and, unless `--keep-branch` (or a CI build) was requested, lets the publish plugin
  delete the now-integrated `fix/` branches.

### Issues: version-tag housekeeping

`BuildPlugin.Issues.cs` subscribes to `World.Events.Issue` and inspects each Repo's `VersionTagInfo` for two situations:

- **`TagsRebuildIssue`** - lightweight tags among the regular version tags (should be annotated) or annotated tags whose
  message can't be parsed. `ExecuteAsync` (i.e. `ckli issue --fix`) rebuilds each one via `CoreBuildAsync` with
  `forceRebuild: true` to recompute and re-store its build content info, replacing the tag if its canonical name changed.
  Whenever `CoreBuildAsync` force-rebuilds a published version (here and in the `maintenance rebuild` commands), the
  rebuilt tag is added to the repository's `PersistentDeferredPushRefSpecs` (and so is the removal of a replaced tag
  here): the next push publishes them, even from another process, so that other clones don't rebuild them again.
- **`NoVersionTagIssue`** - a repository with no version tag at all but a resolvable branch-model root: `ExecuteAsync`
  creates an initial `v0.0.0+fake` tag (or based on `VersionTagInfo.InfVersion`) on the root branch's tip so the
  repository enters the normal versioning flow.

### Supporting types

| Type | Role |
|---|---|
| `CIBuildMode` (internal enum: `Regular`, `CI`, `CIForce`) | Distinguishes `--regular` builds from the default CI ones and from `--ci.0`; threaded through `Roadmap`/`BuildSolution` decisions. `CI` is the default, so `Regular` is the exceptional member. |
| `PublishableStatus` | See above - ordered enum combined by taking the maximum across solutions. |
| `BuilderFunction` (delegate) | The pluggable "actually build this repo" seam used by `CoreBuildAsync`/`SetBuilderFunction`. |
| `BuildOutput` | What a `BuilderFunction` produced: consumed and transitive packages, the temporary packages folder, the deployment assets. Not published, not tagged yet. |
| `BuildImpacts` (enum: `Error`, `Commit`, `Discard`) | What `CoreBuildAsync` does with the [impacts](#build-impacts-what-a-build-leaves-in-the-working-folder) of a build. |
| `FixPackageMapper` | Patch-tolerant `IPackageMapping` used only by the fix workflow. |
| `LocalStringCache` | Generic `$Local`-backed string-set cache; currently used only for the test-run SHA cache. |

### A note on `RebuildOldAsync`/`RebuildVersionAsync`

These two `maintenance rebuild` commands are maintenance tools rather than part of the normal build flow: they replay a
past, already-tagged commit through `CoreBuildAsync` with `forceRebuild: true` to verify it still builds (`rebuild old`
walks stable tags from newest to oldest until one succeeds, tagging failing commits `+invalid` unless `--warn-only`,
and stops without tagging anything on a version that [`ReleaseOnWindows`](#releaseonwindows-release-builds-run-on-windows)
refuses;
`rebuild version` targets one specific version of the current repository). They are typically used to validate the
historical release chain still compiles/tests cleanly, or to force-refresh a tag's recorded build content.
