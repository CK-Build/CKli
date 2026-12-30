# CKli.HotZone.Plugin

**CKli.HotZone.Plugin** builds the cross-repository dependency graph of a World and drives the
workflow for patching an already-released version ("fixing"). It is the plugin that turns the
per-repository information exposed by `VersionTagPlugin`, `BranchModelPlugin` and `ShallowSolutionPlugin`
into a single, ordered, buildable graph — the foundation used by `CKli.Build.Plugin` and
`CKli.Publish.Plugin` to know what to build, in what order.

## Why: the "hot zone"

`VersionTagInfo.HotZoneInfo` (in `CKli.VersionTag.Plugin`) calls the "hot zone" of a repository the
set of tagged commits between its last published stable version (`LastStable`) and the most recent
tag (`TopHot`, possibly a `local/`, CI or `+fake` version). It is, literally, everything that has
happened *since* the last stable release — the zone that is still "hot" (unreleased, moving).

`CKli.HotZone.Plugin` doesn't compute the hot zone itself (that's `VersionTagPlugin`'s job); it
*consumes* it to answer two different but related questions:

- **"What must be built, in what order, across the whole World?"** — answered by `HotGraph`, a
  dependency graph over all repositories' solutions, used to build/publish the *current* hot zone.
- **"How do I ship a fix for a version that is *not* in the hot zone anymore (an older stable
  release), and safely propagate it downstream?"** — answered by `FixWorkflow`, an explicit,
  persisted, multi-repository workflow started with `ckli fix start`.

Both concerns share the same underlying package/dependency-graph machinery (`VersionTagPlugin`,
`ShallowSolutionPlugin`), which is why they live in the same plugin.

## How: `HotGraph`

`HotZonePlugin.GetHotGraph(monitor, branchName, isCIBuild, pivots)` builds a `HotGraph`: it reads,
for every `Repo` of the World, the closest existing branch to `branchName` (see `BranchModelPlugin`),
loads its `.slnx` content via `ShallowSolutionPlugin`, and links solutions together by matching
produced/consumed package identifiers.

- **`HotGraph.Solution`** wraps one repository's solution in the graph. It exposes `Rank` (build
  order — 0 first), `DirectRequirements` / `AllRequirements` (the solutions it depends on),
  `ScriptRequirements` (the solutions that produce a `#:package` of its `Deployment/GenerateAssets.cs`: they are ranked
  before it but are not requirements and don't change the pivot flags; a `//ck-package` of the same script is a regular
  requirement),
  `IsPivot` / `IsPivotUpstream` / `IsPivotDownstream`, and `IsDevSolution` (whether the solution was
  read from a `dev/` branch instead of the regular one).
- **Pivots** are the repositories that triggered the graph computation (e.g. the repos being
  built/published). When pivots are specified, `HotGraph.TopologicalSort` first ranks the pivots and
  their transitive dependencies (`isPivotUpstream`), then ranks everything else as pure downstream
  consumers. When no pivot is specified, every repository is considered a pivot.
- **`dev/` branches**: a solution can be read from its `dev/<branch>` branch instead of the regular
  one. `ConsiderBuildImpact` promotes solutions to `DevSolutions` on demand — this is how "building
  repo A" can pull in the `dev/` branch of a downstream consumer B without requiring the whole World
  to be on `dev/`.
- **`HotGraph.PackageUpdater`** (`GetPackageUpdater`) computes, once every `VersionTagInfo` is
  issue-free, the package-version mappings a build/publish operation needs:
  - `GetAlreadyBuiltMapping(ciBuild)` — versions already published for solutions that don't need a
    rebuild (`SolutionVersionInfo.LastBuiltVersion.VersionMustBuild` is false and there is no code
    change).
  - `WorldConfiguredMapping` — the World's externally-configured package versions
    (`VersionTagPlugin.GetPackagesConfiguration`).
  - `DiscrepanciesMapping` — resolves version mismatches on the same external package referenced by
    different solutions, by picking the greatest referenced version.
- **`SolutionVersionInfo`** (per `Solution`, computed from its `VersionTagInfo`) exposes
  `GetLastBuild(ciBuild)`, whose `VersionMustBuild` / `HasCodeChange` flags tell the build plugin
  whether a solution can be skipped.

`BuildIndexAndRankDisplayState` is a small `ref struct` helper shared by the graph and the fix
workflow renderers to draw the build-index / rank-range gutter (`╓`, `║`, `╙`) seen in `ckli`'s
console output.

`HotZonePlugin.CheckBasicPreconditions(monitor, plannedAction, out allRepos)` is a second, simpler
entry point (not a `[CommandPath]` command) that other plugins call before relying on the graph or
starting a workflow: it checks that no repo is dirty and that no repo's `VersionTagInfo` or
`BranchModelInfo` currently has an issue, logging one error per offending repo. `CKli.Build.Plugin`
calls it from `BuildPlugin.Fix.cs` before building a Fix Workflow.

## How: `branch sync` and `branch list`

These commands, `branch open`, `branch switch` and `branch close`, are implemented by `CKli.BranchModel.Plugin`
(`BranchModelPlugin.SynchronizeBranch`, `DisplayBranchList`, `OpenBranch`, `SwitchBranch` and `CloseBranch`, documented
in [its README](../CKli.BranchModel.Plugin/README.md#commands)) but handled here (`HotZonePlugin.Branch.cs`): a command
is not tied to the plugin that implements its feature, and these ones need a `HotGraph`. `branch open` and
`branch switch --create` synchronize an already opened branch like `branch sync` does. `branch close` merges a branch into its parent: its versions are
resolved with the parent's `HotGraph`, the branch that receives the merge.

Two branches that are built independently both rewrite the references to the World's packages, so merging
a parent's build into its child typically conflicts on the very same `<PackageReference Version="..." />`
lines, each side referencing its own build. These conflicts are resolved the way a build of the branch updates the
references of a solution it doesn't rebuild: `HotGraph.PackageUpdater.CreateVersionResolver( ciBuild )` maps a
package with `GetAlreadyBuiltMapping` (a World package: its producer's last build *for this branch*, the
closest branch toward the root), then `WorldConfiguredMapping` (the World's bounds), and defaults to the
greatest of the two versions (the `DiscrepanciesMapping` rule applied to the two sides). The merges go to the
`dev/` branches, so the graph is the CI one.

The resolver is obtained with `HotGraph.CreateMergeVersionResolver`, not `GetPackageUpdater`: a branch whose parent
has published since its last synchronization doesn't contain the parent's new last stable version, so its
`TagCommitTree` cannot be computed - and bringing that version into the branch is precisely what the merge does.
Such a solution is not an error here: it has no build to offer (its builds are older than the last stable one) and
its packages resolve to the greatest of the two versions.

`CreateVersionResolverProvider` computes the `HotGraph` of a branch the first time a merge of that branch
conflicts on project files and caches it, failure included: a sync or a list without such a conflict never
computes it, and a World with issues (that has no `HotGraph`) still synchronizes everything that merges
cleanly. The aligned merge itself is `ShallowSolution`'s
[`PackageVersionMerge`](../CKli.ShallowSolution.Plugin/README.md#packageversionmerge): any conflict beyond the
package versions is a real conflict.

A real conflict needs a person, and a person needs a merge to work on: by default, `branch sync` leaves the merge
in progress in the working folder (`GitRepository.PrepareMerge`), its package versions already aligned, so that
any Git tool shows only the real conflicts. The `dev/` branch is checked out for this (the person is about to work
on that merge), `ckli status` shows `(merging, N conflicts)`, and the merge that the person commits has the two
original commits as parents; aborting it restores the branch as it was. The synchronization of that repository
fails until the merge is committed: the next `branch sync` then finds it up to date. `branch sync --dry-run`
merges nothing: it computes the merges in the object database (`HotBranch.PredictSynchronize`, from the local
branches: the merges of the remote branches depend on a fetch and are not predicted), displays a summary of their
outcomes and the merges that would be left in progress, and returns what the synchronization would return - so
that a script can test it. `branch open --dry-run` does the same (a missing branch is counted as a creation),
`branch close --dry-run` with `HotBranch.PredictClose`, and `branch list`
displays both predictions for every branch, each one resolved with the `HotGraph` of the branch that receives the merge. The reading of the
branch model is not inert, though: the `AutoFixDevBranch` repairs still happen. `branch close` prepares its merge the same way, on the parent's `dev/` branch: the
branch stays opened until the merge is committed and the close is run again.

`branch list --json` (see [the `--json` flag](../../CKli.Core/CKliCommands/README.md#the---json-flag)) sets `world` and
`branches`, one object per opened branch in display order: `name`, `parent`, `depth`, `link` (null for the root
branch, that has a `repoCount`), and for the other ones `changes` (`changed` and `tips` repositories, `unchanged`,
`weightRepoCount`, `weightProjectCount`), `close` and `sync` (null when nothing would be merged, otherwise
`fastForwards`, `merges` and the `conflicts` and `unknown` repositories).

The merges left in progress are reported to the command (`PreparedMerge`, through the `onPreparedMerge`
callback of `HotBranch.Synchronize` and `HotBranch.Close`) and displayed together at its end, one collapsable
per repository: the repository (linked to its working folder), the checked out branch, what is merged and the
number of conflicts, above the paths in conflict.

```
A merge is left in progress: resolve its conflicts and commit it (or abort it).
> X-Core  ⎇ dev/sierra ← branch 'dev/stable'  1 conflict
│ Conflict.txt
```

`branch open`, `branch switch --create`, `branch sync`, `branch close`, `branch merge` and `ckli pull`/`ckli push` (see below)
prepare merges: the roadmap fails on a conflict.

The roadmap doesn't need this: its `Synchronize` call (`BuildPlugin.RoadmapExecutor`) runs right after
`EnsureExists` created the branch at its start commit, which is the link commit itself.

## How: `branch merge`

`branch merge` (`HotZonePlugin.BranchMerge.cs`) is implemented by `BranchModelPlugin.MergeBranch`, see
[Merging a branch](../CKli.BranchModel.Plugin/README.md#merging-a-branch). It is handled here because it needs:

- **The versions of the target.** The resolver is the one of `branch sync`, for the branch that receives the merge (or its closest
  parent that exists in the World when the target must be created). `IPackageVersionResolver.TryGetWorldVersion` gives the
  version of every World package, conflict or not. When several repositories must be merged, the `HotGraph` is computed
  before the first merge: a merge left in progress would change what it reads.
- **The fixes** (`FixMergeSource`). `fix/vX.Y` designates a `fix/` branch, published or not. `v1.2.4` designates a published
  fix, because `fix publish` deletes the `fix/` branches from the remote. A version that is not behind the last stable one is
  refused: it is not a fix, `branch sync` propagates it. A fix is merged from a single repository, like `fix start`: the
  same version can exist in unrelated repositories. Its upstreams are the producers of the versions that it consumes (their
  `BuildContentInfo`) whose commit the target doesn't contain yet.
- **The starting versions** (`+fake`) that the target inherits: the greatest one of each repository is displayed.

## How: the merge assistant of `pull` and `push`

`ckli pull` and `ckli push` are intrinsic commands: Core merges the tracked branches and knows nothing about
package versions nor about the `dev/` branches. `HotZonePlugin` is the World's `IMergeAssistant`
(`World.SetMergeAssistant`, in its `Initialize`, `HotZonePlugin.MergeAssistant.cs`): once the merges that don't
conflict are done, the pull opens an `IMergeSession` and asks it, for each merge that conflicts:

- `GetAligner`: the `PackageVersionMerge` aligner of the target branch, whose resolver is the branch's `HotGraph`
  (the CI one, computed once per branch for the whole session by the same `CreateVersionResolverProvider` as
  `branch sync`). A branch that is not in the branch model (a `fix/` one) gets no aligner.
- `GetWorkingBranch`: what `--branch <name>` means in the repository: `dev/<name>` when it exists (locally or on
  the remote), else `<name>`. A name that is not a branch of the branch model is taken literally.

## How: the Fix Workflow

A **Fix Workflow** targets a version that already fell out of the hot zone (an old stable release)
and needs a patch, without going through the regular `build`/`publish` flow. It is started, inspected
and cancelled with three commands exposed by `HotZonePlugin`:

| Command | Description |
|---|---|
| `fix start <version> [--move-branch] [--with-empty-commit]` | Starts (or restarts) a Fix Workflow for the given `Major` or `Major.Minor` version of the current repo. |
| `fix info [--json]` | Dumps the current Fix Workflow, if any. With `--json`, the data is `workflow` (null when there is none): `origin`, `fixedVersion` and the `targets` (`repo`, `branch`, `toFixCommit`, `toFixVersion`, `targetVersion`, `rank`). |
| `fix push` | Pushes the targets' `fix/` branches to their remote (creating them if needed) so that another developer can join the fix. The `local/` version tags are deliberately not pushed — see [`Fix-Workflow.md`](../Fix-Workflow.md#sharing-a-fix-in-progress). |
| `fix cancel` | Cancels the current Fix Workflow and destroys the local releases it may have created. |

`fix start`:
1. Resolves the exact stable commit to fix (`toFix`) from the local repo's `fix/vMajor.*` tags and
   refuses if that version is actually inside the hot zone (in that case, the regular
   `build`/`publish` commands must be used instead).
2. Ensures a `fix/vMajor.Minor` branch exists (or is moved, if `--move-branch` is passed) on the
   commit to fix, in the current repo (the *origin*) and, recursively, in every downstream consumer
   that has a `LastMajorMinorStables` tag on the version being fixed (`FixWorkflow.TargetRepo.Rank`
   tracks the propagation depth so unrelated targets can be built in parallel).
3. Raises `HotZonePlugin.OnFixStart` (a `PerfectEvent<FixWorkflowStartEventArgs>`) so other plugins
   can prepare or validate the target branches before the workflow is persisted.
4. Persists the resulting `FixWorkflow` (an ordered `ImmutableArray<FixWorkflow.TargetRepo>`, one
   `.bin` file per World) to `$Local/<world>.FixWorkflow.bin`, so `fix info` / `fix cancel` (and,
   outside of this plugin, `ckli fix build` / `ckli fix publish`) can pick it back up. State besides
   this file is never trusted: the workflow only records *what* to build, not *whether* it has been
   built — that is derived live from the repositories at build time.

`FixWorkflow` is deliberately append-only/immutable once started: it is up to consumers (`fix build`,
`fix publish` — implemented elsewhere) to verify at each step that a fix build doesn't accidentally
change a produced package identifier or bump a dependency outside the fix's own scope.

## How: `project move`

`ckli project move <projects> [--target, -t <folder>] [--dry-run, -d] [--with-tests]` moves projects to a folder of a repository: the current
directory, or the `--target` folder (resolved against the current directory). The projects come from the same
repository (the move inside a repository is more than a `git mv`: the references must follow), from other repositories
of the World, or both. It is implemented by `HotZonePlugin.ProjectMove`.

- **`<projects>`** is a comma-separated list of project names (the `.csproj` names, which are the package names of the
  packable projects). An entry can be prefixed by folders to disambiguate: it is matched against the end of
  `<repository display path>/<project folder's parent>/<project name>`, segment by segment
  (`Tests/My.Project.Tests`, `My-Repo/Tests/My.Project.Tests`). An entry that matches no project, or several, is an
  error that lists the candidates.
- **`--with-tests`** also moves, for each moved project `X`, the project named `X.Tests` of the same repository when
  it exists (found by its name, wherever it is). It is moved as if it were named: the other test projects are named
  explicitly.
- **The moved projects keep their layout relative to each other:** the common folder of their paths is replaced by
  the destination folder. Run from the root of a new repository, projects from another one keep their paths
  (`My.Lib/` and `Tests/My.Lib.Tests/`); run from `Libs/`, `My.Lib/` alone lands in `Libs/My.Lib/`.
- **The solution folder of a moved project is derived from its path** (`MutableSolution.AddProject`): `My.Lib/` is at
  the root of the `.slnx`, `Tests/My.Lib.Tests/` in `/Tests/`. A solution folder left empty is removed, and so are the
  folders left empty on disk.
- **Only the files that git tracks move.** The ignored files of a moved folder (build outputs, the state of a package
  manager, a local setting) are generated for their place, or are not the move's to decide: they stay where they are,
  and the plan says how many stay.
- **The references follow:**
  - inside a repository, the `<ProjectReference>` paths, from and to the moved projects;
  - across repositories, a `<ProjectReference>` that crosses the repository boundary becomes a `<PackageReference>`,
    and a `<PackageReference>` to a package that is now produced by the same repository becomes a
    `<ProjectReference>`. The version written is the one the repository already uses for this package, otherwise the
    target's starting version for a package it receives, or the version the producer offers on the branch (its best
    build for the branch, a CI or `local/` one included, or its greatest built version: a version that exists, so that
    the consumer restores). A build must follow the move, and it rewrites these versions anyway.
  - **a Roslyn component** (`<IsRoslynComponent>true</IsRoslynComponent>`: an analyzer, a source generator) has no
    dependency for CKli: its `<PackageReference>` are left untouched (they pin what it is built against, a package now
    produced by its own repository stays a package reference) and are not dependencies of its repository; its version
    is never the one a new package reference borrows. Its `<ProjectReference>` paths inside a repository follow the
    moved projects like any other.
- **The target's starting version:** when it receives packable projects from other repositories, a `+fake` version
  tag is set on the target's `dev/` branch (`VersionTagPlugin.BumpVersion`) at the next patch above the highest version
  of the target and of these sources (their `+fake` included). A moved package is never produced again in a version a
  source already produced it in. Out of the root branch, it is a **branch fake** (see the VersionTag README): the
  starting version of this branch only, registered to be pushed by the next push, that reaches the root branch with
  the integration of the branch. A branch that is never integrated leaves the root branch's versions untouched.

It refuses, before changing anything, when:
- a repository involved is not clean, or is not on the same branch of the branch model as the target (with or
  without its `dev/` prefix). The move lands on the `dev/` branches: a missing one (a `dev/` branch without commits
  of its own is deleted as useless when the branch model is read) is created and checked out before anything moves;
- a destination folder already exists, or a project would move inside its own folder;
- a test project (named `*.Tests`) would not be in a `Tests` folder (to move test projects alone, run the move from
  the target's `Tests/` folder);
- a reference that crosses a repository boundary targets a project that is not packable (`<IsPackable>false</IsPackable>`
  or a test project): they must move together;
- a `<ProjectReference>` of a Roslyn component would cross a repository boundary: it is never converted, they must move
  together;
- the target and a source would depend on each other (a cycle). Moving the downstream projects first avoids it.

**`--dry-run`** runs the checks and displays the plan, and changes nothing: the moved folders and their solution
folders, the target's starting version, the reference changes. The same plan is displayed after a move.

The other relative paths of a moved project (an `Import`, an item with `..\` such as a linked file) are not rewritten:
the plan warns about each one that wouldn't reach the same file after the move, whatever the depth (a file of a project
that stays in the source repository, a path that changes of meaning with the depth). One that reaches a file that
moves with it, at the same relative place, is fine. Nothing is committed (except the empty commit that may carry the `+fake` tag,
on the target's `dev/` branch): review, build from the World root (the source and the target must both build), and
commit.

## How: `project retire`

`ckli project retire <projects> [--replacement, -r <packageId | url>] [--reason <text>] [--dry-run, -d] [--with-tests]`
turns packable projects into **tombstones**: the last version of a removed (or renamed) package, without code and
without dependencies, whose only content is a transitive MSBuild `.targets` that fails the build of any project that
depends on it with an error (`CKDEPRECATED`) that names the replacement. It applies the CK stack's guideline
["Managing projects and packages across repositories"](https://github.com/signature-opensource/CK-Stack/blob/main/Docs/Guidelines/managing-projects-across-repositories.md).
It is implemented by `HotZonePlugin.ProjectRetire`.

- **`<projects>`** are found in the whole World, as for `project move`.
- **`--replacement`** is the package that replaces the retired ones: its name when the World produces it (the URL of
  its documentation is derived: the `README.md` of its folder on the root branch of its repository, for an http(s)
  origin), or the URL of its README when the World doesn't produce it. The package is then named after the folder that
  holds the README (`.../New.Package/README.md`: a project folder is named after its package).
- **`--reason`** says why, and what to do instead: required without `--replacement`, added to the message with it.
- **`--with-tests`** deletes, for each retired project `X`, the project `X.Tests` of the same repository (and removes
  it from the solution): it has nothing left to test.

It refuses, before changing anything, when a retired project is not packable (it produces no package: delete it), is
already a tombstone, or **is still used by a project of the World** (a `<PackageReference>` anywhere, a
`<ProjectReference>` in its repository): the error lists the consumers. Every project must stop depending on a package
before it is retired; a consumer that is itself retired in the same command, or a test project deleted by
`--with-tests`, doesn't count. Its repository must be clean and on a branch of the branch model: the tombstones land on
its `dev/` branch.

The tombstone keeps the project's name and place: its tracked files are deleted except its `.csproj`, which becomes
the guideline's template (with the project's target framework, the first one of a multi-targeted project, or none when
it is inherited) and a `<Description>`. `MSBuild/<PackageId>.targets` holds the error (its target is named after the
package id, so that several tombstones can be imported by the same project); `README.md` and `docs/Package.md` say only
that the package is deprecated and what replaces it. CKli builds and publishes it as the next version of the package,
**a new Major**: a tombstone breaks its consumers. The command sets a `+fake` version tag on the `dev/` branch at the
next Major above the versions the repository produced (`VersionTagPlugin.BumpVersion`), unless a pending `+fake`
version that the branch contains already is a new Major (a previous retirement): the first build produces exactly this
version. Out of the root branch, it is a branch fake, like the starting version of `project move`: the new Major
reaches the root branch with the tombstones, when the branch is integrated.
The plan warns when every package of a repository is retired, and names what follows the publication of the tombstones
(see "`repo remove` refuses alive versions" below).

**A tombstone is published once.** Once its stable version is published (a version tag of the repository, neither
`local/` nor `building/`, whose produced packages contain it), the project is removed from the root branch: a content
issue of the root branch deletes its folder and removes it from the solution (`ckli issue --fix` commits this on
`dev/stable`), and a build of the root branch (CI or regular) is blocked until it is fixed
(`HotZonePlugin.GetPublishedTombstones`, checked by the roadmap before any build). The other branches keep it: they
publish it again as prereleases until they are merged, which is harmless (the same tombstone, for the consumers of
their prereleases only). Removing it there would remove it from the root branch at the merge, before its stable
version is published.

**`--dry-run`** runs the checks and displays the plan (the tombstones, their message and the starting versions). Nothing is committed: list the
retired projects as deprecated in the repository's `README.md` (one line: it is free-form, the command doesn't edit
it), build from the World root and commit.

## How: `repo remove` refuses alive versions

A repository whose every package is retired is not removed blindly: its published versions may still need a fix, which
can't be done once it has left the World. The plugin handles `WorldEvents.RepoRemoving` (raised by `ckli repo remove`
with the loaded Repo, see [the command](../../CKli.Core/CKliCommands/README.md#repo-remove-name-or-url---no-push---allow-alive-versions---allow-lts)):

1. It fetches the repository's version tags first: a version published (or deprecated) from another clone must be seen.
2. `HotZonePlugin.GetAliveVersions` reads the `VersionTagInfo` (never the raw tags): the **alive versions** are the
   published ones (neither `local/` nor `building/`, not `+fake`) that produced at least one package that is not
   **dead**: deprecated and expired. A deprecation that has not expired is not enough, and the tombstones must die like
   the others. The CI versions are alive like the others: they are published packages. The Inf/Sup version bounds of
   the repository apply: a version outside of them belongs to another World (a LTS one).
3. When the version tags have issues while the repository has published versions, the alive versions can't be reliably
   determined: the removal is refused.

The alive versions are listed with their packages (marked as tombstones, and with the day they die when they are
deprecated) and what to do. Only the tombstones of the current version (`VersionTagInfo.CurrentStable`) can be
deprecated: this plugin is the `VersionTagPlugin.TombstoneDetector` (a release produced a tombstone when, in its tagged
commit, the project of the package is one: the same test as "a tombstone is published once" above). The removal is
refused unless `--allow-alive-versions` is specified, which turns the refusals into warnings. So the end of a
repository is: `project retire` (every project), build and publish the tombstones, deprecate every version (the
current one included, it only produced tombstones), wait for the expirations (or `--immediate`), `repo remove`.
These are the versions of the current World's range only: in a Stack with Long Term Support Worlds, each World that
defines the repository removes it. Only then can `remote archive <url>` archive it: it refuses a repository that a
World of the Stack still defines.

## Plugin wiring

`HotZonePlugin` derives from `PrimaryPluginBase` (see [CKli.Core's README](../../CKli.Core/README.md#plugin-system))
and is constructor-injected with `BranchModelPlugin`, `VersionTagPlugin`, `ShallowSolutionPlugin` and
`ArtifactHandlerPlugin`. Its `.csproj` only lists a `ProjectReference` to `CKli.VersionTag.Plugin`;
the other plugin types are reached transitively — `VersionTag.Plugin` → `ArtifactHandler.Plugin`, and
so on down the `StandardPlugins` dependency chain — which is the general pattern used across these
plugin projects rather than each one listing every plugin it happens to use.
