# CKli.VersionTag.Plugin

Manages the **version tags** on a `Repo`'s commits: discovers, validates, and indexes every version tag in a
repository, computes the next version to build, tracks release dependencies across the whole World, and implements
version deprecation. It is the plugin that turns a bag of git tags into a coherent, queryable release history.

## Why

CKli builds NuGet/artifact releases by tagging commits with [Conformant SVersions](https://github.com/CK-Build/CK-SVersion/blob/stable/CK.SVersion/README.md#definition-of-a-conformant-sversion) (`v1.2.3`,
`v1.2.3-alpha.1`, CI builds, etc.), using the CK.SVersion library (`CK.Core.SVersion`, `CSVersionKind`, `SVersionChange`...).
Tags alone are a flat, unordered set with no guarantee of consistency: duplicate versions, versions on the wrong
commit, gaps in the Major.Minor.Patch sequence, orphaned CI tags, etc. `VersionTagPlugin` is the component that:

- **Parses and validates** every tag in a repo against the Conformant SVersion rules + CKli's own conventions (`local/`, `building/`
  prefixes; `+fake`, `+deprecated`, `+invalid` build metadata; `ci.0`/`--ci.0` markers), and turns the valid ones
  into an indexed, conflict-free view (`VersionTagInfo`).
- Computes the **"hot zone"**: the span of commits between the last published stable version and the current
  highest ("top hot") version tag reachable from any branch. This hot zone is what `CKli.BranchModel.Plugin` walks
  to compute branch synchronization, and what a build process walks to determine "what to build next".
- Decides the **next version number** for a build (`TagCommitTree.ComputeTargetVersion`), taking into account
  Conventional Commits (`feat:`, `BREAKING CHANGE`, ...), branch name (prerelease suffix), and CI commit depth.
- Maintains a cross-repository **release graph** (`ReleaseDatabase` / `RepoReleaseInfo`) built from the
  `Consumed`/`Produced` package lists embedded in each tag's annotation, so that a release's producers and consumers
  can be found without re-parsing every repo.
- Implements **version deprecation** (`+deprecated` tags with an expiration date) and propagates it transitively to
  every downstream consumer in the Stack.

### Where it sits in the plugin ecosystem

| Plugin | Relationship |
|---|---|
| `CKli.ArtifactHandler.Plugin` | Required dependency (constructor-injected). Supplies `BuildContentInfo` (the `Consumed`/`Produced`/`AssetFileNames`/`Transitive` payload written into a tag's annotation) and performs the actual artifact deletion behind `DestroyLocalRelease`. |
| `CKli.BranchModel.Plugin` | Required dependency. `VersionTagPlugin` registers itself as the World's `ITagCommitProvider` (`branchModel.SetTagCommitProvider(this)`) so that `HotBranch.Synchronize` can resolve, for `Regular`/`CI`-linked branches, "what was last built on the parent branch". |
| A Build plugin (e.g. the project that drives `dotnet build`/`pack`) | Consumer. Calls `VersionTagInfo.TryGetCommitBuildInfo` to validate a candidate (commit, version) pair before building, then `CommitBuildInfo.ApplyReleaseBuildTag` to tag the result. |
| `CKli.Publish.Plugin` | Consumer of the release graph (`ReleaseDatabase`) and of published/local version state to decide what can be pushed to a feed. |
| CKli.Core's `tag list/fetch/pull/push/delete` commands | Generic git-tag transport (any tag, any ref) — VersionTag.Plugin does **not** implement these; it only interprets *version* tags once they exist locally. |

A World enables this plugin (indirectly, by referencing it from a plugin that needs versioning) whenever it produces
versioned artifacts (NuGet packages, etc.) that must be reproducibly built and released from git tags.

## How

### Base type and construction

`VersionTagPlugin` is a `sealed partial class VersionTagPlugin : PrimaryRepoPlugin<VersionTagInfo>,
BranchModel.Plugin.ITagCommitProvider`. As a `PrimaryRepoPlugin<T>` it is always instantiated, and it creates one
`VersionTagInfo` per `Repo` on demand (cached, like any `RepoPluginBase<T>`).

```csharp
public VersionTagPlugin( PrimaryPluginContext primaryContext,
                          ArtifactHandlerPlugin artifactHandler,
                          BranchModelPlugin branchModel )
```

At construction it subscribes to `World.Events.Issue` (to report per-repo version-tag issues through `ckli issue`)
and to `World.Events.CreateLTS` (to cut the version range between the new LTS World and the current one), and
registers itself as the `ITagCommitProvider` for the `BranchModelPlugin`.

### Configuration

Global, on the `<VersionTag>` element under the World's `<Plugins>`:

```xml
<VersionTag AutoFixRemovableTag="false" RemoveUselessFakeTag="false">
  <Packages>
    <Package Name="SomeExternalPackage" Version="3.2.1[LockMajor]" />
    <Package Name="AnotherExternalPackage" Version="1.0.4[Lock]" />
    <Package Name="Microsoft.AspNetCore.*" Version="8.0.0[LockMajor]" />
  </Packages>
</VersionTag>
```

| Attribute/Element | Meaning |
|---|---|
| `AutoFixRemovableTag` (bool, default `false`) | If true, tags identified as safely removable (superseded, duplicated, resolved by a `+invalid`, ...) are deleted locally as soon as they are discovered, instead of only being reported as an issue. |
| `RemoveUselessFakeTag` (bool, default `false`) | If true, a `+fake` tag whose real version has since been published is deleted locally instead of kept around. |
| `DeprecationPolicyEnabled` (bool, default `true`) | `false` disables the deprecation policy temporarily, without losing its settings. |
| `DeprecationDays` (int, default 30) | The delay of the deprecations that the policy creates. |
| `KeepSupersededCI` (bool, default `true`) | `false`: the policy deprecates the CI builds whose base version is published (`v1.0.1--ci.*` once `v1.0.1` exists). |
| `KeepLastCICount` (int, no default) | Per CI line (the CI builds of a base version), only the last N builds are kept. |
| `KeepLastCIDays` (int, no default) | Per CI line, the builds younger than D days are kept. With `KeepLastCICount`, a build is kept if either keeps it. |
| `KeepSupersededPrerelease` (bool, default `true`) | `false`: the policy deprecates the prereleases (and their CI builds) when a greater stable version is published. |
| `KeepClosedBranchVersions` (bool, default `true`) | `false`: the policy deprecates the versions of a branch line that is no longer in the Branch Model. |
| `<Packages><Package Name="..." Version="..."/></Packages>` | World-wide declared **version bounds** for packages that are consumed but not produced by any repo in the Stack (external dependencies). The `Name` is an exact package identifier, or one with `*` wildcards that covers a family. Exposed via `GetPackagesConfiguration` as a `PackageBounds`. |

**The deprecation policy** is World-wide: there is none until a `Keep*` attribute deprecates something. It never
selects the current version, a stable version, or a version that a living release (not deprecated, not selected)
consumes: that one is kept until its consumers move on. It runs in `ckli version cleanup` (unless `--no-policy`;
`--dry-run` lists what it would deprecate, rule by rule, and the propagation of these deprecations) and after a successful `publish --regular` (on the published
repositories and the published branch's versions). The reason recorded in the tag is "Deprecation policy: <rule>.".

These attributes are *plugin attributes*: `ckli plugin info` describes their current value and
[`ckli plugin set RemoveUselessFakeTag true`](../../CKli.Core/CKliCommands/README.md#plugin-set-name-value)
(or `ckli plugin unset RemoveUselessFakeTag`) writes them without editing this file by hand. The
`<Packages>` element has no such support: it must be edited in the World definition file.

The `Version` is a [`SVersionBound`](https://github.com/CK-Build/CK-SVersion), not a single version: it is the
range of versions this World accepts for that package. It is parsed by `SVersionBound.TryParse`, so it is a base
version optionally followed by its restrictions between brackets:

| `Version` | Accepts |
|---|---|
| `3.2.1` | Any version `>= 3.2.1`, CI versions excluded. This is a **floor**, not a pin. |
| `3.2.1[Lock]` | `3.2.1` and nothing else: a true pin. |
| `3.2.1[LockMajor]` | Any `3.x` at or above `3.2.1`. |
| `3.2.1[LockMinor,Stable]` | Any stable `3.2.x` at or above `3.2.1`. |
| `3.2.1[AllowCI]` | `>= 3.2.1`, CI versions included. |

A bound that excludes its own base version is a configuration error, and so is a duplicated `Name`.

In the `Name`, **each `*` stands for any sequence of characters**, possibly empty. That covers a family in one
line instead of one per identifier - and covers the member the family gains next week:

| `Name` | Matches |
|---|---|
| `Microsoft.AspNetCore.*` | A **prefix** family: `Microsoft.AspNetCore.Http`, `Microsoft.AspNetCore.Authentication.OpenIdConnect`... This is what a *framework coupled* family needs - those packages only ship assets for their own .NET generation, so on a `net8.0` World they must all stay on `8.x`. |
| `*.Abstractions` | A **suffix** family: `CK.Core.Abstractions`, `Microsoft.Extensions.Configuration.Abstractions`... |
| `CK.*.Engine` | A **role** family whatever sits in the middle: `CK.IO.Engine`, `CK.DB.Zone.Engine`... A `*` crosses the dots - it is any sequence of characters, not one segment. |
| `CK.Core` | Exactly that identifier, and nothing else. |

Both ends matter: `CK.*.Engine` does **not** match `CK.IO.Engine.Tests`, because the last literal is anchored at
the end of the identifier - and `Microsoft.AspNetCore.*` does not match `Microsoft.AspNetCore`, because the `.` is
part of the literal. A `*` matches an empty sequence, so `CK.*.Engine` does match `CK..Engine`.

```xml
<Packages>
  <!-- The exception comes FIRST: it is reached only if nothing above it matched. -->
  <Package Name="Microsoft.AspNetCore.Authentication.OpenIdConnect" Version="8.0.30[Lock]" />
  <!-- ...and the rest of the ASP.NET Core family stays on 8.x. -->
  <Package Name="Microsoft.AspNetCore.*" Version="8.0.0[LockMajor]" />
</Packages>
```

### The first `<Package>` that matches wins

**The declaration order is the priority order**, exactly like the routes of a web router: `deps update` walks
the `<Package>` elements from top to bottom and stops at the first `Name` that matches the identifier it is
resolving. Nothing else is taken into account - not how specific a `Name` looks, not whether it is exact or a
pattern:

| | |
|---|---|
| **Order decides, and only order** | `Microsoft.AspNetCore.Http` before `Microsoft.AspNetCore.*` is that family's exception; the *same* line written after the family would never match, because the family already answered. |
| **Coarse after fine** | `Microsoft.AspNetCore.*` then `Microsoft.*` means "the ASP.NET Core family, then everything else Microsoft". Written the other way round, `Microsoft.*` answers first and the finer line is dead. |
| **Matching is case insensitive** | Like package identifiers everywhere else. |
| **A duplicated `Name` is an error** | Not a priority: the second one could never match anything. |
| **A `Name` needs one literal character** | A name made only of `*` is refused: a bound carries a base version, so it applies to a family and not to every external package of the World. Two consecutive `*` are refused too - always a typo, since one already matches any sequence. |
| **An unreachable `<Package>` is a warning** | A rule declared after one that already covers it can never answer - a family written before its own exception is the usual way to get there. The configuration still means something coherent (the family bound applies), so the command warns and runs. |

```
<Package Name="Microsoft.AspNetCore.Http" /> can never match: <Package Name="Microsoft.AspNetCore.*" /> is
declared before it and already covers it. The first <Package> that matches wins, so an exception must be
declared before the family it excepts.
```

Order over specificity is a deliberate choice, and not NuGet's
([`packageSourceMapping`](https://learn.microsoft.com/en-us/nuget/consume-packages/package-source-mapping) ranks
its patterns by prefix length). **It is what makes a `*` usable anywhere in a `Name`**: a specificity ranking has
no canonical answer as soon as patterns overlap in more than one way - for `X.IO.Thing` matched by both
`X.*.Thing` and `X.IO.*`, "longest literal prefix" and "most literal characters" pick *different* winners - so
ranking would have forced the wildcards to stay in the one place where length is a total order. First-match-wins
needs none of that, and a new kind of `Name` can be added later with its priority already defined by where you
write it.

A matched bound then applies **exactly as if the identifier had been named**: a rule decides what a bound
covers, never what it does. Mind that the "bring an out-of-bound reference back to the base version" half of a
bound applies family-wide too, so a pattern broader than the family it means drives real edits - where an
exact `Name` that matches nothing is simply inert. `ckli deps update --dry-run` reports which rule holds or
moves which identifier: that report is the place to check a pattern's reach before applying it.

This bound is an **invariant of the World**, and the two consumers enforce it the same way: a referenced version
that is in its bound is left alone, one that is not is brought back to the bound's base version.

- `ckli build` (through `HotGraph.PackageUpdater.WorldConfiguredMapping`) rewrites the out-of-bound references of
  the solutions it builds.
- [`ckli deps update`](../CKli.Build.Plugin/README.md#deps-update-aligning-the-external-dependencies) does the same,
  and the bound also caps what it may propose: a World Reference or a feed that offers a version outside the bound
  is refused, and with `--with-nuget` the greatest version *inside* the bound is the target (so `3.2.1[LockMajor]`
  tracks the latest `3.x` and ignores a published `4.0.0`).

Per-repo, under that repo's plugin configuration element:

| Attribute | Meaning |
|---|---|
| `InfVersion` | Exclusive lower bound: tags `<= InfVersion` are ignored. Read/written via `XNames.InfVersion`; set by [`ckli world lts create`](#worldeventscreatelts--cutting-the-version-range-of-a-new-lts) on the default World, and by `SetInfVersion` for a one-time .NET 8 migration path (which must be called before the repo's `VersionTagInfo` is created). |
| `SupVersion` | Exclusive upper bound: tags `>= SupVersion` are ignored. Only meaningful in an LTS World — in the default World it is a warning and gets stripped automatically. Set by [`ckli world lts create`](#worldeventscreatelts--cutting-the-version-range-of-a-new-lts) on the new LTS World. |

### Commands

| `[CommandPath]` | Purpose |
|---|---|
| `version bump` | Sets a `+fake` version tag on the repo's root (or `dev/`) branch to retroactively start a new Major.Minor.Patch line above every currently known version, cleaning up now-superseded local builds and higher `+fake` tags first (a pushed one is deleted from the remote: a `+invalid` can't cancel a `+fake`). |
| `version deprecate` | `[Repo]`. Marks a published version of the current repository as `+deprecated` (with an expiration date computed from `--immediate`/`--days`), or only some of its packages (`--package`), and recursively propagates the deprecation to every repo/version in the Stack that (transitively) consumes it. Never the *alive* version of a repository (see below). It only takes a version: a package instance (`Id@Version`) is refused with the commands to use instead (`--package` from the producing repository, or `package deprecate`), and a branch name with `branch deprecate`. |
| `branch deprecate <branch>` | `[World]`. Deprecates every published version of that branch's line (its prereleases and their CI builds, `BranchName.Match`) in every repository of the World, as one propagation, whatever the current folder. The branch is `dev/alpha` or `alpha`; the stable branch is refused. The branch doesn't have to be opened: a closed or discarded branch keeps its published versions, they are found by their line (`explo/name` or `alpha`..`zulu`). |
| `version cleanup` | Cleans the expired deprecations of the World: deletes their packages from the NuGet feeds that could have received them and from the NuGet global cache; when the whole release has expired, its local artifacts and its Git provider release. The `+deprecated` tag then records `Cleaned: <day>` (and `Kept: <targets>` for what refused). `--dry-run` displays it. `--immediate` deprecations are cleaned at once, and a regular `publish` cleans the published repositories afterwards (the releases of the published branch, all of them for a stable branch; a failure is only a warning). Immutable feeds (`Retention="Immutable"`) are kept. |
| `package info` | Displays the published versions of a package, grouped by the repository that produces it (name, url): the state of each version (regular, deprecated until its expiration with its reason, dead), the current version, the tombstones and the `--ci.0` names. |
| `package deprecate` | Deprecates a package in every published version that produced it (one `version deprecate --package` per version, one propagation, one event). The *alive* version is skipped, and so are the versions in which the package is already deprecated, unless `--allow-update`. |

Both commands take `IActivityMonitor` and `CKliEnv` first, matching the plugin command convention. Selected
parameters:

- `version bump <version>` — `version` must be a stable `Major.Minor.Patch` (no prerelease/build metadata), greater
  than every existing non-fake, non-local version and within `[InfVersion, SupVersion[`.
- `version deprecate <version> [--reason <text>] [--days <n> | --immediate] [--package|-p <ids>] [--allow-update] [--dry-run|-d]` — `--days`/`--immediate`
  are mutually exclusive when creating; `--allow-update` is required to edit an existing, non-expired `+deprecated`
  tag. The packages of the repository's **current** version (`VersionTagInfo.CurrentStable`: the top stable that
  was actually published — `HotZone.LastStable`, or the published stable below it when that one is, or carries, a
  `+fake`) can't be deprecated, unless they are tombstones: deprecating them would leave the repository with nothing
  usable at all. Publish a replacement first (the previous version is then no longer the current one), or retire the
  projects and publish their tombstones. The tombstones are known through `TombstoneDetector` (an
  `ITombstoneDetector` that the HotZone plugin registers: without it, nothing of the current version can be
  deprecated). This guards the *creation* of a deprecation only — a deprecation is irreversible, only its expiration
  can change, so `--allow-update` still works on an already deprecated package of the current version.
  `--package` (repeatable or comma separated) names packages the version produced: only they are deprecated, the
  release stays a regular one for the others. Naming every produced package is deprecating the whole release.
- `package info <id or id@version> [--json] [--consumers|-c] [--with-dead-versions] [--feeds]` — runs from anywhere in the
  World. The dead versions are hidden unless `--with-dead-versions` (or a version is named). `--consumers` lists the
  releases of the World that consumed each version (directly). With `--json`, the data is `package` and `producers`:
  `[ { "repo", "url", "versions": [ { "version", "ci0Name", "state" ("regular", "deprecated" or "dead"), "current",
  "tombstone", "expiration", "reason", "consumers": [ { "repo", "version" } ] } ] } ]` (`consumers` only with
  `--consumers`).
  A package that the World doesn't produce is **external**: its versions are the ones consumed by the World's
  releases and the ones in the NuGet global cache, with the metadata of their `.nuspec` (repository url and commit,
  project url, authors, description; `NuGetHelper.Cache.ReadNuspecMetadata`). `--feeds` adds the versions published
  on the World's NuGet feeds (network). The versions are grouped by the nuspec's repository url; in JSON these
  producers have `"external": true` and a `null` repo, and each version has `consumed`, `cached`, `feeds` and the
  nuspec metadata instead of a state. A package found nowhere is an error.
- `package deprecate <packageId> [--reason <text>] [--days <n> | --immediate] [--allow-update] [--dry-run|-d]` — runs from anywhere
  in the World: every published version (CI ones included) of the repository that produced the package gets an entry
  for that package only (the whole release when the package is the only one it produced).
- The three deprecation commands (`version deprecate`, `branch deprecate`, `package deprecate`) take `--dry-run`: the
  whole propagation is computed and nothing is written, pushed or cleaned. Its summary lists the releases that would
  be deprecated per repository, counts the package versions that would leave the feeds (now when expired, on
  expiration otherwise) and adds what the listeners of [`VersionDeprecationPreview`](#versiondeprecated--the-extension-point-this-plugin-offers)
  would do: the published profiles that would be deprecated or removed. The impact of a deprecation can be huge:
  deprecating a widely consumed release reaches every release that consumes it, transitively.
- A deprecation ends with a summary: the releases deprecated, listed per repository (the tag creations are only
  logged), their expiration, where
  the propagation stopped and whether the tags have been pushed. The cleanup (`version cleanup`, and the one that
  follows an `--immediate` deprecation) displays one line per cleaned release ("Cleaned 'X/v1.0.0': package(s) A, B
  removed from NuGet, Signature-OpenSource.": each package deletion is only logged) and ends with its own summary:
  the releases cleaned, the ones left expiring and why (a feed that refuses more deletions for now, or errors) with
  the command that finishes the job.

Note: the day-to-day raw tag transport commands (`tag list`, `tag fetch`, `tag pull`, `tag push`, `tag delete`) live
in **CKli.Core**, not in this plugin — VersionTag.Plugin only reasons about tags once they're present locally.

### `World.Events` subscriptions

`World.Events.Issue` (`IssueRequested`): for every requested repo it calls `Get(monitor, repo)` (building/caching
the `VersionTagInfo`) and lets it `CollectIssues` into the issue screen.

`World.Events.CreateLTS` (`LTSCreated`), described next.

### `World.Events.CreateLTS` — cutting the version range of a new LTS

`ckli world lts create <@ltsName>` clones the default World's definition; this plugin's `Sync` handler
(`VersionTagPlugin.LongTermSupport.cs`) splits the version range of every repository between the two Worlds and
strips the new World's branch model. `ComputeRepoLTSVersions` computes the plan and validates it; `LTSCreated`
only applies it, so a refusal writes nothing at all.

Per repository the **cut** is `Major + 1` of the version it currently offers (`HotZone.LastStable`), so a `v1.2.4`
cuts at `2.0.0-0` and a `v0.4.1` at `1.0.0-0` — the 0.x convention that treats the Minor as the breaking axis is
deliberately *not* applied, unlike `SVersion.SetNextVersionNumbers( SVersionChange.Major )`. It becomes:

- the new LTS World's `SupVersion`, so that World keeps every version produced so far (and keeps its cloned
  `InfVersion`);
- the default World's `InfVersion` (`RepoLTSVersion.NextInfVersion`), so that World starts a new line above the cut.

**The cut is written as its `-0` prerelease** (`2.0.0-0`, not `2.0.0`). Both bounds exclude themselves, so a cut
that a repository could actually produce would belong to *no* World at all. `-0` is the smallest possible version
of its `Major.Minor.Patch` and is not a Conformant SVersion, so nothing can ever land on it — and
`BuildPlugin`'s "Missing initial version" fix, which builds its `+fake` tag from `InfVersion`'s
`Major.Minor.Patch` alone, then starts the default World exactly *at* the cut (`v2.0.0+fake` → `v2.0.0`). This is
the same projection `MigrationPlugin.InitializeInfVersionFromMaster` applies.

`ComputeRepoLTSVersions` refuses the creation when:

- any repository has a version issue, or any has a branch issue (`TryGetAllWithoutIssue` on both plugins);
- the version a repository currently offers is `building/`/`local/`, `+fake` or `+deprecated` — there would be no
  published version to cut at;
- a repository has a **pending `local/`/`building/` release** (`VersionTagInfo.GetLocalReleases`), even though the
  version it offers is published;
- any repository has a `dev/` root branch, locally or on its remote (both fetched): a LTS starts "clean", from a
  fully published World - a publication integrates and deletes that branch;
- any repository's root branch differs from its remote one, once fetched. Everything above is decided on the local
  repositories: a root branch behind its remote misses another developer's publication, which would end up below
  the cut and on no LTS branch. This runs under the `publish` lock that the command holds.

Every offending repository is listed, not just the first, and nothing is written on refusal — `ComputeRepoLTSVersions`
decides, `LTSCreated` only applies.

`LTSCreated` also registers a creation step (`CreateLTSEventArgs.AddCreationStep`, run once every handler has
accepted) that creates the **LTS root branch** (`@ltsName/stable`) of every repository on
`RepoLTSVersion.LTSRootCommit` — the commit of `HotZone.LastStable`, the last published version — and pushes it.
The LTS starts with its last published version, and what may follow it on the root branch stays in the default
World. The branch is created in the default World's repositories (they share their remotes with the LTS World's
ones) and deleted once pushed: the LTS World's clones obtain it from the remote. It has to be on the remotes
before the command ends, otherwise a `ckli world lts clone` run later would fix the missing root branch from what
the default root has become since. A remote branch already on the right commit is accepted (a previous attempt
pushed it), one elsewhere is an error.

It also registers a **final step** (`CreateLTSEventArgs.AddFinalStep`, run once the new World is committed and
pushed) that gives the default World its initial versions: `CreateInitialFakeVersion` tags `v{cut}+fake` on the
root branch of every repository - after an empty commit, since the tip carries the last published version and a
`+fake` must not share a commit with another version - and both are pushed. It runs last because a retry must find
the default World unchanged; `CreateInitialFakeVersion` is also what the Build plugin's "Missing initial version"
fix uses, so `ckli issue --fix` repairs a failed final step.

The checks are independent, so several can hold at once. Each one details the repositories it concerns and
contributes a short reason; the last error then **names the actual cause(s)** —
`Unable to create a Long Term Support world: no published version at all and pending local releases.` — instead of
a catch-all. That is why the message belongs to `ComputeRepoLTSVersions` and not to its caller: it is the only one
that knows which check failed. The two `TryGetAllWithoutIssue` refusals log nothing extra, since their own message
already names the repository *and* the operation it blocks.

The pending-release check is the one none of the others can make: `HotZone.LastStable` does not see a `local/`
release of a repository that *has* a published version (a `local/` `TagCommit` heads `LastStables` only when it
carries a `FakeVersion`), and the `dev/` check does not either, because a non-CI build integrates and deletes the
`dev/` branch as it goes. Left alone, such a version is *below* the cut, so it would land in the new LTS World
while the code it was built from continues in the default one — the developer has no way to tell where his pending
work went. `GetLocalReleases` is the probe (`RemovableTags` plus `AllVersions` filtered on `IsBuildingOrLocal`),
shared with `DestroyLocalReleases`; the remedy is to publish the release or let a new build supersede it.

The `dev/` check is a **tip-SHA comparison**, which is worth knowing when writing a test: a World arranged by the
fake build harness never satisfies it, because the harness leaves the repositories' content — version tag included
— on `dev/stable` with `stable` behind. An `LTSCreateTests` arrange therefore has to publish first.

The new World's `<BranchModel>` keeps only its root branch (`BranchNamespace.CreateForLTS`), written by a single
`WriteConfiguration()` call: it sets `Root` and replaces the cloned `<Prerelease>` and `<Explo>` elements (both
empty here), leaving `AutoFixDevBranch` alone. Both halves are
in the **configuration** form — without the `{LTSName}/` prefix — because `BranchNamespace` prepends that prefix
itself when it reads back, and the `Root` parser rejects a name that does not match `^[a-z][0-9a-z_-]+`: an
`@net8/stable` value makes the new World unloadable (`Invalid Root branch name in BranchModel
configuration`), and a leftover `<Explo>` is the same failure from the other side (its `Parent` no longer
resolves). That form is `BranchName.ConfigurationName`, and it is what every BranchModel config writer uses —
see `BranchModel/README.md`.

The event args expose `GetLTSRepositoryElement( Repo )` to reach a repository's `<Repository>` element in the
clone. Use it rather than matching on the `Url` attribute: that attribute holds a *Repository Proxy* name instead
of an url whenever `StackRepository.LocalProxyRepositoriesPath` applies (which is the case for every test fixture).

### `VersionDeprecated` — the extension point this plugin offers

```csharp
public PerfectEvent<VersionDeprecatedEventArgs> VersionDeprecated => _versionDeprecated.PerfectEvent;
```

Raised at the very end of `version deprecate` and `package deprecate`, once every `+deprecated` tag it implies has been created or updated
**and pushed**: the deprecation is public when a handler sees it.

Each listener picks its own handler kind — `Sync`, `Async` or `ParallelAsync` — and that choice is the listener's
alone. The only constraint a `PerfectEvent` puts on the *sender* is that raising it is awaited, which is why
`DeprecateVersion` is a `Task<bool>` command (`MethodAsyncReturn.Task` in the generated dispatch). The plain
synchronous `event Action<T>` of `World.Events.Issue` / `BranchModelPlugin.ContentIssue` would have kept the command
synchronous at the cost of forcing every listener to be synchronous too.

| Member of `VersionDeprecatedEventArgs` | Meaning |
|---|---|
| `Origin` | The first release the command deprecated: a root of the deprecation, and the first of `Releases`. |
| `Deprecation` | The origin's `DeprecationEntry`: its `Reason` and the `Expiration` at which the packages must leave the feeds. |
| `HasExpired` | Whether that expiration has passed — the version tags are gone and the packages must leave the feeds. It governs the whole propagation: a reached consumer is tagged with the origin's expiration and an already deprecated one keeps only the earlier of the two, so an expired origin means every release here has expired. `--immediate` expires it at once. |
| `Releases` | Every release that is now deprecated, or some packages of which are — the roots plus the consumers the propagation reached and could tag. |
| `DeprecatedReleases` | The `Releases` with the packages deprecated in each one (empty: the whole release). |
| `DeprecatedPackages` | Those flattened to `PackageInstance`s: each deprecated package identifier at the version its release published. |
| `IsPreview` / `AddPreview(string)` | True when raised by `VersionDeprecationPreview` (a `--dry-run`): nothing has been written, the listener changes nothing and describes what it would do with `AddPreview`, a line of the dry run's summary. |

A `--dry-run` raises `VersionDeprecationPreview` instead, with the same arguments: it is a distinct event so that a
listener of `VersionDeprecated` never mistakes a dry run for a real deprecation. `CKli.Publish.Plugin` listens to both.

`Releases` is deliberately **not** the propagation's `visited` set. `EnsureImpliedDeprecatedTag` adds a release to
`visited` even when it stops there — no version tag left, or a `+fake` one — and only warns; such a release carries no
`+deprecated` tag and must not be mirrored as deprecated. The two collections are built side by side for that reason.

A handler that throws fails the command: `SafeRaiseAsync` logs the exception and answers false. That is the honest
outcome — the tags are pushed and cannot be taken back, but whatever mirrors them is stale, and re-running
`version deprecate --allow-update` is harmless. Its current consumer is
[`CKli.Publish.Plugin`](../CKli.Publish.Plugin/README.md), which takes the `Sync` slot and deprecates the published
profiles that carry any of the `DeprecatedPackages`.

### Version tag vocabulary

A version tag's `SVersion.ParsedPrefix` and build metadata drive how it's interpreted:

| Marker | Meaning |
|---|---|
| *(none)* | A **regular**, published version. |
| `local/v...` | A version built but not yet pushed — purely local ("rolling" build; replaced by the next local build on the same branch). |
| `building/v...` | Same idea as `local/`, used while a build is in progress (both are `IsBuildingOrLocal`). |
| `+fake` | Manually placed to bridge a gap the normal rules would reject (e.g. starting `v2.0.0` without a `v1.x.y` history), always stable, always considered published. Created by `version bump`. A `+fake` that the root branch doesn't contain is a **branch fake** (see below). |
| `+deprecated` | A published version some packages of which (or all) must no longer be consumed. Its annotation is one or more entries (`Reason:`, `Expiration:` and, when it doesn't cover the whole release, `Packages:`) followed by the original `BuildContentInfo`. A package dies at the earliest expiration of the entries that cover it; the release is *deprecated* when every package it produced is, and *dead* when every one is dead: only then is its regular version tag removed. A partially deprecated release stays a regular one. Created/updated by `version deprecate` and `package deprecate`. A CI version can be `+deprecated`. |
| `+invalid` | A "poison pill" that cancels a specific bad version everywhere it appears in the Stack; purely a coordination artifact, safe to remove once the bad tag is gone everywhere. |
| `ci.0` / `--ci.0` (`CINumber == 0`) | A CI-numbered mirror of a non-CI tag on the *same* commit (same-commit dual versioning for "rank 0" repos with no upstream dependencies): a second name of the same release. When its base is a published version, the base's `+deprecated` tag covers it (the propagation follows the consumers of both names, and both tags go when the release dies); deprecating the `--ci.0` name is an error that names the base. When its base is a `+fake`, it is the only published name: it is deprecated as `v{X}--ci.0+deprecated`, attached to the base `TagCommit` when the tags are read. |

### Key types

| Type | Role |
|---|---|
| `VersionTagPlugin` | The plugin itself: commands, `ITagCommitProvider` implementation, per-repo `VersionTagInfo` factory (`Create`), release/deprecation orchestration. |
| `VersionTagInfo : RepoInfo` | Per-repo state: `InfVersion`/`SupVersion`, the version→`TagCommit` index, `HotZone`, issue lists, and operations (`TryGetCommitBuildInfo`, `DestroyLocalRelease(s)`, `AddReleaseBuildTag`, `RemoveTagCommit`). |
| `VersionTagInfo.HotZoneInfo` | The `LastStable`/`TopHot` pair plus a `TagCommitTree` builder/cache (`GetTagCommitTree`) that walks commit ancestry from any tip down to `LastStable`. |
| `TagCommit : ITagCommit` | One valid version tag bound to its commit; exposes `IsFakeVersion`/`IsDeprecatedVersion` (the whole release)/`HasDeprecatedPackages` (some, with `DeprecatedInfo` and `DeprecatedTag`)/`IsDeadVersion`/`IsRegularVersion`/`IsBuildingOrLocal`, an optional paired `CI0Version`/`CI0VersionTag`, an optional paired `FakeVersion`, and `CanBearVersion` (guards against 2 incompatible versions on one commit). |
| `TagCommitTree` | A breadth-first slice of commit history between a branch tip and `HotZoneInfo.LastStable`; computes `SVersionChange` (via prior tags + Conventional Commits parsing) and the actual next `SVersion` (`ComputeTargetVersion`). |
| `CommitBuildInfo` | Result of a validated "can I build this (commit, version)" check; exposes `InformationalVersion`, `ReleaseConfiguration` (never for a CI version: CI builds are always in Debug, see the static `IsReleaseConfiguration`), and `ApplyReleaseBuildTag` to actually write the tag. |
| `BuildContentInfo` *(from CKli.ArtifactHandler.Plugin)* | The parsed content of a version tag's annotation: `Consumed` (`PackageInstance` list) / `Produced` (package ids) / `AssetFileNames` / `Transitive` (NuGet's resolved transitive packages, absent from an annotation written before they were recorded — see `HasTransitive`). Backbone of the release graph. |
| `DeprecatedTagInfo` | Parsed content of a `+deprecated` tag's annotation: its `Entries`, the original `ContentInfo`, the package states (`IsDeprecated`, `IsDead`, `GetExpiration`) and the release states (`IsWholeRelease`, `HasExpired`: dead). The original single-deprecation format reads as one whole release entry. |
| `DeprecationEntry` | One deprecation of a `+deprecated` tag: `Reason`, `Expiration`, `DaysDelay`, `HasExpired` and the `Packages` it covers (empty: `IsWholeRelease`). |
| `VersionTagPlugin.ReleaseDatabase` | World-wide, lazily-built graph of `RepoReleaseInfo` nodes, indexed by produced `PackageInstance`; supports `GetDirectConsumers`/`GetAllConsumers` traversal used by `version deprecate`. |
| `RepoReleaseInfo` / `RepoKey` | A (repo, version) release node with its direct/all producers and consumers, and `HasAllLocalArtifacts`. |
| `TagConflict` (internal enum) | Classifies why two tags collided: `DuplicateInvalidTag`, `InvalidTagOnWrongCommit`, `SameVersionOnDifferentCommit`, `CI0VersionOnOtherCommit`, `DuplicatedVersionTag`. |
| `VersionTagInfo.RebuildMode` (`[Flags]`) | `None` / `AllowRebuildCommit` / `AllowRebuildVersion` / `CheckPreviousVersion` and their combinations — governs how strict `TryGetCommitBuildInfo` is about reusing a commit or a version. |
| `VersionTagInfo.RemovableVersionTagIssue : World.Issue` | The auto-fixable issue that deletes a batch of locally removable tags when executed via `ckli issue --fix`. |
| `XNames` | Shared `XName`s for the plugin's XML configuration (`InfVersion`, `SupVersion`, `Version`, `AutoFixRemovableTag`, `RemoveUselessFakeTag`). |

### `VersionTagInfo.Create`: building the per-repo tag index

`VersionTagPlugin.Create(monitor, repo)` is where a repo's raw git tags become a `VersionTagInfo`. It is a
multi-pass algorithm (see `VersionTagPlugin.cs`):

1. **First pass** (`FirstTagCollect`) walks every git tag, keeps only tags that are `GitRepository.IsCKliValidTagName`
   and parse as a conformant `SVersion` inside `]InfVersion, SupVersion[`, and buckets them: `+invalid` markers,
   `+deprecated` tags (parsed via `DeprecatedTagInfo.TryParse`, or flagged bad if unreadable), CI `.0` markers, and
   otherwise "regular" tags (parsed via `BuildContentInfo.TryParse`, or flagged as
   `lightweightOrUnreadableRegularTags` if the annotation can't be read — these become an auto-fixable "rebuild"
   issue reported by the Build plugin).
2. `+invalid` tags are applied to cancel out any matching bad/unreadable tag collected so far.
3. **Second pass** builds the `SVersion -> TagCommit` index (`v2c`), resolving collisions: `+fake` vs. regular,
   `+deprecated` vs. regular, two regular tags on the same commit (best one wins by annotation quality then `v`
   prefix), or a genuine conflict (recorded in `tagConflicts`). While doing so it tracks `topHot` (greatest version)
   and `lastStable` (greatest published, non-local stable version — or a `+fake`/its associated `local/` peer).
4. `ci.0` tags are then matched to their base (same commit, `CINumber` cleared) `TagCommit` or turned into a conflict
   / removable tag.
5. If `AutoFixRemovableTag` is set (and no blocking conflicts/issues exist), removable tags are deleted locally right
   away; otherwise everything is surfaced through `CollectIssues` for `ckli issue`.
6. `HotZoneInfo.Create` flags a "hot zone issue" when `topHot` is inconsistent with `lastStable` (e.g.
   `topHot > (lastStable.Major+1).0.0` with no `+fake` covering the gap) — this must be fixed manually.
   `topHot == (lastStable.Major+1).0.0` is accepted when it is a `building/` or `local/` release: that is what a
   breaking change builds, and it is not a `lastStable` until published (a published one would be the `lastStable`).
   A `topHot` that is a version of a branch fake (`SameStableAs`) is accepted too.

### Branch fakes

**A `+fake` that none of the root branches contains is a branch fake** (`TagCommit.IsBranchFake`,
`VersionTagInfo.BranchFakes`). The root branches are `stable`, `dev/stable` and their `origin/` remote branches; when
none exists (the very first version), every fake is a root one. A branch fake is set by `BumpVersion` on another hot
branch (`project move` and `project retire` run on an `explo/` or prerelease branch): a starting version decided on a
branch belongs to that branch.
- **It is not a repository-wide version:** it never is the `lastStable` nor the `topHot`, and it is not in the
  `LastStables`. The root branch's versions are unchanged as long as the branch is not integrated, and the other
  branches don't have to synchronize.
- **It is the base of the trees that contain it:** `TagCommitTree.Base` is the greatest branch fake met by the walk
  (greater than the `LastStable`), the `LastStable` otherwise. The walk still ends at the `LastStable`. A branch fake
  is collected even when a version built on its commit is the `TagCommitsBySha` entry of the commit, and a branch fake
  overtaken by the root branch (not greater than the `LastStable`) is ignored.
- **It reaches the root branch with the integration of its branch** (`branch close`): contained by `dev/stable`, it is
  a regular (root) `+fake` the next time the tags are read. A branch that is never integrated leaves the root
  branch untouched.
- **It is pushed by the next push** (`GitRepository.AddPersistentDeferredPushRefSpecs`): the branch's versions are
  based on it, the other clones must see it to compute the same versions. A fake tag deleted before being pushed is
  removed from them (`RemovePersistentDeferredPushRefSpecs`).
- **It has a commit of its own:** on a branch tip that the root branch contains (a branch without commits of its own),
  `BumpVersion` creates an empty commit for it, as it does when the tip already bears another version.
- **Two fakes can't declare the same version:** a `BumpVersion` on a branch replaces only the branch fakes that
  this branch contains (on the root, only the root fakes) and fails when another branch's fake has the same version.
  `project move` and `project retire` start above every existing fake.
- **It records its branch:** a branch fake is an annotated tag whose message names its branch and its `dev/` branch
  (`TagCommit.RecordedBranchName`, `RecordedDevBranchName`).
- **An abandoned branch fake is removed by `ckli issue --fix`.** It is abandoned when its recorded branch is not in
  the branch model anymore (`branch discard`) AND no git branch has its name or its `dev/` name, locally or
  as an `origin/` remote branch: as long as one exists, another clone may work on it and it is pending. It is not
  abandoned either when another branch of the branch model contains it (a child opened on the branch, or `branch merge`):
  it is the starting version of that branch. The fix
  destroys the `local/` versions based on it and deletes the tag, from the remote too when it has it (a `+invalid`
  can't cancel a `+fake`: `vX+invalid` cancels every `vX`, and `vX+fake+invalid` is not conformant). Its persistent
  deferred push is forgotten. A branch fake on which a published version is based (a version with its
  Major.Minor.Patch on a commit that contains it) is kept: it is what makes that version understandable. A fake that
  doesn't record its branch (created by hand) is never considered abandoned.

### Computing the next version

`TagCommitTree.ComputeTargetVersion` (called by a Build plugin) starts from the tree's `Base` (`HotZone.LastStable` or
a branch fake, that keeps its Major.Minor.Patch like any `+fake`), bumps it by the
requested/inferred `SVersionChange` (`GetVersionChange`, driven first by any intermediate tag's own delta, then by
Conventional Commit headers / `BREAKING CHANGE` in the commit range up to the hot zone), applies the branch name as
a prerelease suffix with an auto-incremented prerelease number, and finally sets the CI depth
(`GitRepository.ComputeCommitDepth`) when a CI build is requested.

**The CI number is the commit depth: the longest path from the `Base` to the tip** (plus one when the build adds a
commit). A depth is not unique: another history from the same base can have the same one (a `dev/` branch replaced
after its CI build, typically after an interrupted publication). When the CI version is already tagged (`building/`,
`local/` or published) on another commit, the next free CI number is used (logged at Info): the build would
otherwise fail on "This version has already been produced", and a version rebuilt under the same number is a trap for
the consumers' NuGet caches.

**In a Long Term Support World (the only one with a `SupVersion`), a Major change is a Minor one**, whatever asked
for it (a `!` conventional commit, a `BREAKING CHANGE`, an upstream): a LTS World never changes its Major, and since
its cut is the next Major, this keeps every version below its `SupVersion`. The `vChange` is capped in place, so the
roadmap's propagation to the downstream repositories sees the capped change too.

`VersionTagInfo.TryGetCommitBuildInfo` is the gate a Build plugin calls before producing that version: it checks
`InfVersion`/`SupVersion` bounds, that the target commit/version pair doesn't collide with an existing one (unless
`RebuildMode` explicitly allows it), that no tag conflicts exist, and (via `FindBaseCommitByVersion`) that there is
no gap in the Major/Minor/Patch sequence relative to `LastStables` — unless bridged by a `+fake` (a branch fake is the
base of its versions on the commits that contain it). These sequence
rules govern the creation of a version: a forced rebuild (`allowRebuildVersion`) of a published version on the commit
that already bears its tag (a valid one or the lightweight/unreadable one being rebuilt) skips them, otherwise the
first version of a repository (it has no base) or a version after a gap in the old history could never be rebuilt.

### Release graph and deprecation

`ReleaseDatabase` indexes every produced `PackageInstance` (from each `TagCommit.BuildContentInfo.Produced`) to its
producing `RepoKey`, then lazily builds `RepoReleaseInfo` nodes with direct/transitive producer and consumer sets by
walking `Consumed` package lists. `version deprecate` uses this graph (`GetDirectConsumers`) to walk outward from the
deprecated version and create/refresh a `+deprecated` tag (with the earliest expiration) on every downstream
consumer, pushing tag creations (and removals, once dead) to each repo's remote via
`PersistentDeferredPushRefSpecs`: when this final push fails, the next push of the repository publishes them.

What the propagation reaches from a deprecated release:

- **Its CI builds**, for the same packages: deprecating `v1.0.1` deprecates `v1.0.1--ci.*` (and `v2.0.0-alpha.1`
  covers `v2.0.0-alpha.1.ci.*`): the CI versions whose version without its CI part is the deprecated one.
- **The consumers of the deprecated packages only** (`RepoReleaseInfo.GetDirectConsumers( monitor, packages )`).
  A consumer is deprecated as a whole: its `BuildContentInfo` doesn't say which of its own packages use the
  deprecated ones. Its reason names the path: `Deprecated by X-Libs/1.0.1 (Lib.B)`.

The propagation obeys the same current-version rule as its root: a consumer whose **current** version still consumes the
deprecated one is left alone, with a warning, and the walk stops there and on that repository's own consumers — the
same warn-and-stop treatment as a consumer whose version tag is missing or is a `+fake`. That repository must publish
a replacement first; the deprecation can then be replayed.
Once that is done it raises [`VersionDeprecated`](#versiondeprecated--the-extension-point-this-plugin-offers) with the
releases it actually tagged, so the deprecation can be mirrored outside the tags.

## Notable design notes from the code

- Comparisons and ordering intentionally reverse `SVersion.CompareTo` (`TagCommit.CompareTo`) so that
  `VersionTagInfo.LastStables` lists the newest version first.
- `SetInfVersion` exists only to support a one-time .NET 8 migration (replacing a legacy `MinVersion` attribute) and
  is explicitly documented as removable "one day" — which requires changing the `S0` scenario test, whose
  `ckli maintenance migrate net8` step is what drives `MigrationPlugin.InitializeInfVersionFromMaster` into it.
  That is also why `DoSetInfVersion` clears a legacy `MinVersion` attribute alongside writing `InfVersion`.
  `SetInfVersion`'s `!HasRepoInfoBeenCreated` guard is what makes it unusable from the `CreateLTS` handler (which
  must read every `VersionTagInfo` before it can compute a cut): the two share the private `DoSetInfVersion`
  instead, and the LTS path accepts the now-stale `VersionTagInfo` because the World is closed immediately after
  the event.
- The hot-zone commit walk deliberately avoids LibGit2Sharp's `CommitFilter`/`QueryBy` and walks `Commit.Parents`
  manually, because git's TREESAME pruning can skip parents when empty commits are involved (see comments in
  `HotZoneInfo.CreateTagCommitTree`).
- That walk is **breadth-first by level** (a "0-1 BFS": an untagged commit's parents stay at its level and are
  processed first, a tagged commit's parents wait for the next level). `TagCommitTree.GetBestBuildFor` reads its
  content level after level, so the content is sorted by level and a commit reachable along several paths gets
  its smallest level. This matters for a merge commit whose two parents lead to version tags, which is what a
  synchronized CI link has (its own builds on one side, its parent's on the other): the closest build of the
  branch is found on both sides at the same level, and the branch's own one wins.
