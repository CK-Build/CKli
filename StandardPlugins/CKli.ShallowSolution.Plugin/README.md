# CKli.ShallowSolution.Plugin

**CKli.ShallowSolution.Plugin** gives other CKli plugins a cheap, read-only model of a .NET repository's solution:
which `.csproj` projects it contains and which NuGet packages they consume — for *any* commit or branch, not just
whatever happens to be checked out on disk.

It exposes **no `[CommandPath]` commands** and **subscribes to no `World.Events`**. It is a foundation library plugin:
a `PrimaryPluginBase` that other primary plugins take as a constructor parameter and call directly. Despite what the
name might suggest, it does **not** generate or maintain a repo-spanning aggregate solution (nothing like the
`CKli-Plugins.slnx` that the plugin-collection machinery maintains in a Stack's `*-Plugins` folder) — every operation
here is scoped to a single `Repo`'s own solution file.

## Why

Reasoning about ".NET repository content" — what projects exist, what they depend on, whether a package needs
bumping — is something several other plugins need repeatedly and at scale:

- **`CKli.BranchModel.Plugin`** reads a repo's solution on every relevant branch to detect content issues
  (`ContentIssueBuilder`/`ContentIssueEventArgs` call `TryGetShallowSolution` for the "GitContent" branch).
- **`CKli.HotZone.Plugin`** (via `CKli.VersionTag.Plugin` → `CKli.ArtifactHandler.Plugin` → `CKli.BranchModel.Plugin`)
  builds its dependency graph (`HotGraph`) by calling `GetShallowSolution` for each repo/branch pair it walks.
- **`CKli.Build.Plugin`** (which depends on `CKli.HotZone.Plugin`) uses the same solutions to compute build/publish
  roadmaps and version bumps.

Doing this properly — resolving `TargetFramework`s, transitive references, lock files, MSBuild imports — needs real
tooling (MSBuild evaluation, [Buildalyzer](https://github.com/daveaglick/Buildalyzer), or an actual `dotnet
restore`/build). `ShallowSolutionPlugin`'s own doc comment calls its approach "simple (even brutal), but it covers
our current needs": it only reads the `<Project Path="..." />` entries of a `.slnx` file, the `.csproj` files they
point to, and any `Directory.Build.props` / `Directory.Packages.props` reachable from each project up to the solution
root. No property expansion, no dependency resolution, no MSBuild involved — just enough XML to know **which
projects exist**, **whether each is packable**, and **which packages (`PackageReference` / `PackageVersion`) are
consumed**, at whatever version is literally written in the file.

The payoff of that trade-off: a solution can be analyzed straight out of the Git object database, from a `Commit`
that was never checked out, and many repos/commits can be batch-analyzed quickly (e.g. while computing a `HotGraph`
or a publish roadmap) without ever running `dotnet restore`.

### Convention

A repo's solution file must be a `.slnx` (the newer XML solution format) named after the repository itself: for a
repo displayed as `CKli`, the plugin expects `CKli.slnx` at the repository root
(`Repo.DisplayPath.LastPart + ".slnx"`). Read paths that require the file fail loudly when it's missing; the mutable
path (`MutableSolution`) is more forgiving and can migrate/rename an existing `.sln` into that convention (see
below).

## How

### `ShallowSolutionPlugin` — the entry point

```csharp
public sealed class ShallowSolutionPlugin : PrimaryPluginBase
{
    public ShallowSolutionPlugin( PrimaryPluginContext primaryContext );
    // ...
}
```

Being a `PrimaryPluginBase`, it is always instantiated once per `World` (it reads no `<ShallowSolution>` configuration
element — `PrimaryPluginContext.Configuration` is never touched) and is injected by constructor into whichever other
primary plugin needs it, e.g. `BranchModelPlugin( ..., ShallowSolutionPlugin shallowSolution )`.

| Member | Purpose |
|---|---|
| `GetShallowSolution(monitor, repo, branch, useWorkingFolder)` | Loads the `GitSolution` for a branch tip. The `.slnx` file is **required**; an error is logged and `null` returned if missing. Throws if `branch.IsRemote`. |
| `TryGetShallowSolution(monitor, repo, branch, useWorkingFolder, out solution)` | Same, but the `.slnx` file is **optional**: returns `true` with `solution == null` when absent (not an error), `false` only on an actual failure. |
| `GetRequiredContent(monitor, repo, commit, useWorkingFolder)` | Same idea for an arbitrary `Commit` (not necessarily a branch tip); returns a plain `GitSolutionContent` (no `Repo`/`Branch` attached). |
| `GetFiles(commit, useWorkingFolder)` / `GetFiles(tree)` | Returns an `INormalizedFileProvider` over a commit's/tree's content. Results are cached in a private `Dictionary<string, TreeFolder>` keyed by `Tree.Sha`, so re-analyzing the same commit is cheap. |
| `UpdatePackages(monitor, repo, mapping, updated)` | Convenience wrapper: `MutableSolution.Create(monitor, repo)` then `MutableSolution.UpdatePackages`, for the **currently checked-out** working folder. |

The `useWorkingFolder` flag on every read method controls the file source: when `true` **and** the requested commit
is the branch/repo `HEAD`, files are read straight from the physical file system (`CheckedOutFileProvider`);
otherwise they always come from the Git object database via LibGit2Sharp (`TreeFolder`), regardless of what is
currently checked out. The XML doc is explicit about the danger of misusing this: a working-folder provider "must not
be used anymore" once another commit gets checked out — "or kittens will die" — because it has no cache and no
tracking.

### Uniform file access: `INormalizedFileProvider`

```csharp
public interface INormalizedFileProvider
{
    IDirectoryContents? GetDirectoryContents( NormalizedPath sub );
    IFileInfo? GetFileInfo( NormalizedPath sub );
}
```

A trimmed-down `Microsoft.Extensions.FileProviders.IFileProvider`: it uses CK.Core's `NormalizedPath`, drops the
`Watch` API, and returns `null` instead of the usual "not found" sentinel objects. Two internal implementations
(`GitFile/` folder):

- **`TreeFolder`** wraps a LibGit2Sharp `Tree`, so a commit that was never checked out can still be browsed like a
  file system. It compensates for a `.git/config ignorecase` quirk (a case-insensitive lookup, e.g. `nuget.config` vs
  `NuGet.config`, can silently fail against `Tree` indexers) by falling back to a linear case-insensitive scan.
- **`CheckedOutFileProvider`** wraps a `PhysicalFileProvider` over the repo's working directory, with the same
  case-matching care so callers see the on-disk casing regardless of the casing they queried with.
- **`GitFileInfo`** adapts a LibGit2Sharp `TreeEntry` to `IFileInfo`/`IDirectoryContents` so both providers expose the
  identical `Microsoft.Extensions.FileProviders` shape.
- **`FileInfoExtensions`** adds `ReadAsText()` / `ReadAsBytes()` helpers on top of `IFileInfo`.

### Parsing projects and packages: `CommonSolution`, `GitSolutionContent`, `GitSolution`

`CommonSolution.LoadAllProjectFiles` (internal `static`, shared by both the read-only and the mutable paths) is the
actual solution walker:

1. For every `<Project Path="..." />` under the `<Solution>` root, resolves `Path` through the
   `INormalizedFileProvider`, loads it as XML, and hands `(path, XElement)` to a `collector` callback.
2. For every distinct folder between that project and the solution root, the root included (deduplicated via a
   `HashSet<string>` so a shared parent is only visited once), also loads — if present — `Directory.Packages.props` then
   `Directory.Build.props`, walking up folder by folder, feeding each to the same `collector`.
3. Missing `<Project Path="...">` targets are only warned about; anything else failing to parse aborts the whole walk
   (`false`).

`GitSolutionContent` turns that walk into a read-only model via its `collector`:

| Member | Meaning |
|---|---|
| `Projects` (`IReadOnlyList<Project>`) | One entry per `.csproj`. `Project.Path`, `Project.Name` (file name without `.csproj`), and `Project.IsPackable` (lazily read from `<PropertyGroup><IsPackable>`, `null` if absent) and `Project.IsRoslynComponent` (`<PropertyGroup><IsRoslynComponent>true`, case insensitive). |
| `Consumed` (`IReadOnlySet<PackageInstance>`) | Every package id + `SVersion` found across `<PackageReference>` (in `.csproj` and `Directory.Build.props`) and `<PackageVersion>` (in `Directory.Packages.props`, i.e. NuGet Central Package Management), and the `//ck-package Name@Version` directives of `Deployment/GenerateAssets.cs` (first class references: the packages the deployment adds to an App end up inside the published application). A `<PackageReference VersionOverride="...">` wins over its own `Version`; a `<PackageReference>` with neither attribute contributes nothing (its version is assumed centrally managed). **One version per package identifier** — see below. |
| `ScriptConsumed` (`IReadOnlySet<PackageInstance>`) | The "second class" references: the `#:package Name@Version` directives of `Deployment/GenerateAssets.cs` (`GenerateAssetsScript`). A directive without version is centrally managed (skipped), a floating or invalid version is warned and skipped, a package of the solution itself is ignored (the script can only use a version that exists before the build). The one version per package identifier rule covers both sets. A `//ck-package` (a line comment: `dotnet` restores nothing for it) is not here but in `Consumed`; its version is required (a missing or invalid one is an error) and a package of the solution itself is an error. They order the builds and are upgraded with the projects, but the `HasUpdates` methods don't consider them: they never trigger a build. |
| `HasUpdates(mapping)` | Whether any consumed package would change version under a single `IPackageMapping`. |
| `HasScriptUpdates(mapping)` | Whether a `ScriptConsumed` package would change version: when the solution is built for another reason, the script update is one more change to commit. |
| `HasUpdates(mapping, ref updates)` | Same, and collects the diffs into a `PackageMapper`. |
| `HasUpdates(action, mappings...)` | Checks several mappings in priority order per package, invoking `action(package, newVersion, mappingIndex)` for each match. |

#### Roslyn components and `<PackageReference Remove="..." />`

The references are collected while the files are loaded and consumed once every project is known, in load order:

- **A Roslyn component has no dependency.** A project with `<IsRoslynComponent>true</IsRoslynComponent>` (an analyzer,
  a source generator) targets the compiler that runs it and pins the version of the compiler packages it is built
  against: its `<PackageReference>` are not even read, the ones it inherits from a `Directory.Build.props` don't
  count for it, they are not checked by the one version rule below and `MutableSolution.UpdatePackages` never updates
  (nor saves) its file. `PackageVersionMerge` doesn't align it either, the real build doesn't record its packages
  (see the ArtifactHandler plugin) and HotZone's `project move` leaves its references untouched.
  **Under Central Package Management, pin with `VersionOverride`:** a `<PackageReference Include="..." />` without
  version takes it from the `<PackageVersion>` of `Directory.Packages.props`, which is shared by the whole solution:
  CKli consumes and updates that version for the regular projects, so the analyzer's version would move with it. A
  `<PackageReference Include="Microsoft.CodeAnalysis.CSharp" VersionOverride="4.8.0" />` is the analyzer's own and,
  like all its references, is ignored.
- **A `<PackageReference Remove="A;B" />` of a project file removes the packages** from what was defined before it,
  like MSBuild (Conditions aside): the project's own previous references and all the ones it inherits. A
  `Directory.Build.props` reference is consumed only if at least one regular project inherits it and doesn't remove
  it. A Remove that removes nothing is a warning, not an error. In a `Directory.Build.props`, a Remove is ignored
  (with a warning).
- **A `<PackageReference Update="..." />` can only change metadata.** One without version (`PrivateAssets`,
  `IncludeAssets`...) is skipped. One with a `Version` or `VersionOverride` (attribute or element) is an **error**:
  it would give the package another version in one project only, which the one version rule below refuses anyway,
  and the version the build must update would be in an item that only exists by reference to another one.

#### One version per package identifier, per repository

A repository may reference a package identifier in **one version only**. `GitSolutionContent.AddConsumed` enforces
it while collecting, and a violation is an **error**: the solution does not load at all, so every command that needs
it fails with a message naming the identifier, both versions and both files.

This is decided on the *shallow* read, which ignores every `Condition` — so two conditional
`<PackageReference>` across target frameworks are two versions and are refused like any other pair. That is
deliberate: a single version per identifier is what the whole dependency model is made of. The mapping that aligns
and rewrites references (`IPackageMapping`, and `Roadmap.PackageMapping` above it) maps a package identifier to a
single version and structurally *cannot* express two, and a produced package carries one version for each of its
dependencies.

Note what is **not** covered by this rule:

- **Discrepancies between repositories are expected and are not an error.** They are transient and healed by the
  build: `HotGraph.PackageUpdater.Discrepancies` collects them across solutions and `DiscrepanciesMapping` maps each
  to the greatest referenced version, which `MutableSolution.UpdatePackages` then writes. Only the repository-local
  case is refused, and precisely *because* nothing can heal it: aligning it would silently rewrite one of the two
  references and change what the developer wrote.
- **A `VersionOverride` is exempt.** Under Central Package Management it exists precisely to differ from the declared
  `<PackageVersion>`, and it is the only legal way to say so (a `<PackageReference Version="...">` alongside a
  `<PackageVersion>` is the NuGet error NU1008). It is not recorded as the first version met either, so a later
  regular reference is compared against the central declaration rather than against the override.

`GitSolution : GitSolutionContent` adds nothing but identity: the `Repo` and `Branch` it was read from (used by
callers, e.g. `HotZone.Plugin`, that need to report *where* a project/package came from). It is only constructible
through `ShallowSolutionPlugin.GetShallowSolution`/`TryGetShallowSolution`.

### Mutating solutions on disk: `MutableSolution`

`MutableSolution` is the only writable side of the plugin, and it only ever touches the **physical working folder**
of an already-checked-out `Repo` — never Git history.

`MutableSolution.Create(monitor, repo)` first locates the solution file through `FindSolutionFile`, which tolerates a
messier reality than the strict read path:

1. If the conventional `<RepoName>.slnx` exists, use it (warn if the file system entry's casing differs).
2. Else, if a `.sln` file exactly named `<RepoName>.sln` exists, it's a legacy solution: migrate it in place with
   `dotnet sln "<file>" migrate` (via `ProcessRunner.RunProcess`), delete the old `.sln`, and treat the resulting
   `.slnx` as authoritative.
3. Else, if exactly one `.slnx` (or, failing that, exactly one `.sln`) file of *any* name exists at the repo root,
   rename it to the conventional name.
4. Any other situation — no candidate, or more than one `.sln`/`.slnx` candidate, or both an exactly-named `.sln` and
   an unrelated `.slnx` present at once — is reported as an error and the whole operation aborts.

Once loaded, it supports two kinds of mutation. The projects of the solution are edited by `RemoveProject` (the
solution folders left empty are removed) and `AddProject` (in the solution folder derived from the project's path:
`Tests/My.Lib.Tests/My.Lib.Tests.csproj` goes in `/Tests/`, see `GetSolutionFolderPath`), then `Save` writes the
`.slnx`. `ReadProjectPaths(monitor, repo)` lists the projects of a repository's `.slnx` without the side effects of
`Create`.

`UpdatePackages(monitor, mapping, updated)` updates the package versions: it re-walks every project
and `Directory.(Build|Packages).props` file via `CommonSolution.LoadAllProjectFiles` (this time with
`LoadOptions.PreserveWhitespace`, to keep diffs minimal), rewrites each `<PackageReference>`'s `VersionOverride`
and/or `Version` attribute (the Remove and Update items and the project files of the Roslyn components are skipped, a
`Directory.Build.props` is updated even if every project removes one of its references) (and each `<PackageVersion>`'s `Version` attribute) using
`IPackageMapping.TryGetMappedVersion`, and saves every touched document back with `XmlHelper.SafeSave` (which keeps the newline of the existing file: a
file the repository stores with LF is not rewritten with CRLF on Windows). It then rewrites
the `#:package Name@Version` and `//ck-package Name@Version` lines of `Deployment/GenerateAssets.cs` the same way (a text
rewrite of the version only; the packages of the solution itself are left alone). Which
identifiers it looks at, and which unmapped version it complains about, is decided by `IPackageMapping.GetMappingType`
(see below): a `None` identifier is skipped without even reading its version, a `Mapped` one whose current version the
mapping doesn't recognize produces a warning — not an error — and a `KnownName` one is left alone silently. The method's
doc comment explains the motivation: `dotnet package update`
only operates on one project at a time and silently no-ops when a package isn't found — unusable for a batched,
multi-repository update.

### Editing the references of a project: `MutableProject`

`MutableProject.Load(monitor, workingFolder, path)` loads a `.csproj` with its whitespaces. It exposes its
`ProjectReferences` (with the repository-relative path of the referenced project) and its `PackageReferences`, and
edits them: `SetProjectReference` sets the path of a `<ProjectReference>` or converts a `<PackageReference>` into one,
`SetPackageReference` converts a `<ProjectReference>` into a `<PackageReference>`. `SetLocation` follows a project
moved by the caller, and `Save` writes it back. This is what `ckli project move` (HotZone) uses.

### `PackageVersionMerge`

The other writing side, and it writes **objects only**: `PackageVersionMerge.CreateAligner(git, getResolver, onAligned)`
is the [`MergeSidesAligner`](../../CKli.Core/README.md#merges-predicted-committed-or-left-in-progress) that the merges of
`GitRepository` (`PredictMerge`, `CreateMergeCommit`, `PrepareMerge`) call when a merge conflicts. Two branches built
independently both rewrite the references to the World's packages, on the very same lines: git cannot merge them, but
an `IPackageVersionResolver` knows the version both sides must reference. Core does the merge; this only rewrites its
two sides.

- **The versions are aligned before merging, not repaired afterwards, across the whole solution.** A solution
  references a package identifier in one version, so each side has one version per `(package, attribute)`, read
  from the project files of its solution: the `.slnx` projects and their `Directory.*.props`
  (`CommonSolution.LoadAllProjectFiles`). A project file that is not in the solution (a template whose references
  are placeholders) is neither read nor rewritten, nor is the project file of a Roslyn component (it pins its own
  versions: a conflict in it is a real one). Every version that differs between the two sides is set, in the
  solution's project files of **both** sides, to what the `IPackageVersionResolver` answers. Both aligned trees are
  committed as children of their original commit (so the merge base doesn't change) and merged by git: the version
  lines have been changed the same way on both sides and don't conflict, and since nothing is matched by path, a
  project file renamed on one side and updated on the other merges like any rename. **Whatever still conflicts is a
  real conflict.** The merge commit (or the merge left in progress) has `[ours, theirs]`, the original commits, as
  parents.
- **The project files are `MutableSolution.UpdatePackages`' ones**: `<PackageVersion Version>` in a
  `Directory.Packages.props`, `<PackageReference Version|VersionOverride>` in any other `*proj` file and in
  `Directory.Build.props`. `Version` and `VersionOverride` are aligned separately (an override exists to differ).
- **It is a text edit of the attribute value**: nothing else changes in the files (layout, encoding, BOM, line
  endings), unlike `MutableSolution`'s `XElement` round trip. Only the identifiers that differ between the two
  sides are touched: aligning the others is the next build's business.
- **`getResolver` is called only when it is needed**: at least one conflict is in a project file and, when the
  merge must resolve every conflict to be committed (`mustResolveAll`), all of them are. A null resolver (it must
  have logged why) aligns nothing: the package versions conflict too. `onAligned` receives the versions that have
  been aligned. `CKli.HotZone.Plugin` provides the resolver from the branch's `HotGraph`.

`PackageVersionMerge.CreateWorldAligner(git, getResolver, onAligned, onUnresolved)` is the aligner of a merge that no link
propagates (`ckli branch merge`), always called (`alwaysAlign`): the references to the World's packages
(`IPackageVersionResolver.TryGetWorldVersion`) are set to the versions of the branch that receives the merge, whatever the
merged side references and even when nothing conflicts. The other packages are aligned as above, only when they conflict.
`onUnresolved` receives the merged side's versions that the resolver doesn't know.

### Package mappings: `IPackageMapping`, `PackageMapper`, `BrutalPackageMapper`, `PackageBounds`

```csharp
public interface IPackageMapping
{
    bool IsEmpty { get; }
    PackageMappingType GetMappingType( string packageId );
    SVersion? GetMappedVersion( string packageId, SVersion from );
}
```

`PackageMappingExtensions.TryGetMappedVersion` adapts `GetMappedVersion` to the usual `bool` + `out` pattern.

`PackageMappingType` is what tells an *exact* mapping from a *relaxed* one, and it is answered **per identifier**
because a null `GetMappedVersion` means two different things:

| Value | The mapping… | A null `GetMappedVersion` is… |
|---|---|---|
| `None` | doesn't handle the identifier at all | normal — the reference's version is not even read |
| `KnownName` | handles the identifier, but not necessarily every version of it | "this version is fine as it is" |
| `Mapped` | handles the identifier and every version of it | a reference the update failed to reach — `MutableSolution` warns |

The values are ordered from the weakest to the strongest, which a mapping that falls back from one mapping to
another uses to combine them: `Roadmap.Mapping` takes the greater of the World bounds' and the discrepancies'
answers, because `KnownName ?? Mapped` cannot answer null while `KnownName ?? None` can. Getting this wrong is not
cosmetic — a relaxed mapping answering `Mapped` makes every build of a World that declares `<Packages>` bounds warn
about each in-bound reference it correctly left alone.

Three implementations are provided here (`CKli.Build.Plugin`'s `FixPackageMapper` and `Roadmap.Mapping`, and
`CKli.HotZone.Plugin`'s `LastBuildVersionMapping`, are the others):

- **`PackageMapper`** — the precise mapper, `Mapped`. Each `(packageId, fromVersion)` pair maps to an explicit
  `toVersion` (`TryAdd`/`Add`; idempotent, conflicts on a differing target for the same `(id, from)`), so different
  current versions of the same package can map differently, or not map at all. It implements
  `ICKVersionedBinarySerializable` (`[SerializationVersion(0)]`), so a computed mapping — e.g. one produced while
  walking a Build roadmap — can be persisted or transmitted. `PackageMapper.Empty` is a shared no-op instance.
- **`BrutalPackageMapper.Create(mappings)`** — `Mapped`. Wraps a plain `IReadOnlyDictionary<string, SVersion>`
  (package id → target version; must use `StringComparer.OrdinalIgnoreCase`, checked at construction) and ignores the
  *current* version entirely: any known package id is always mapped to its target version.
- **`PackageBounds`** — the World's bounds, and a `KnownName` mapping over them: it maps only what is *outside* its
  bound, to that bound's `Base`, and a version that satisfies its bound is left alone. A `[Lock]`ed bound accepts its
  base version only, so it behaves exactly like a `BrutalPackageMapper` on that version. This is what backs the
  World's [`<VersionTag><Packages>`](../CKli.VersionTag.Plugin/README.md#configuration) configuration.
  The bounds themselves are an **ordered** `ImmutableArray<Rule>`, each rule a package name in
  which every `*` matches any sequence of characters (a name without one is an exact identifier).
  `TryGet(packageId, out bound, out origin)` returns the
  bound of the **first rule that matches** - the declaration order is the priority, nothing is ranked by specificity -
  and `origin` is that rule's `Name`, so a report can say *which* rule holds a package back. Matching is
  `OrdinalIgnoreCase`. The scan is linear by construction: no exact-name index could be consulted first without
  changing the answer. `Rule.Covers(other)` tells whether a rule matches everything another one matches, which is
  how an unreachable rule - one declared after a rule that covers it - is detected and warned about.
  `PackageBounds.Empty` is a shared no-op instance.

## Key types at a glance

| Type | Role |
|---|---|
| `PackageBounds` | The World's `<VersionTag><Packages>` version bounds: an ordered list of names with `*` wildcards, resolved first-match-wins. Itself a `KnownName` `IPackageMapping` over them. |
| `ShallowSolutionPlugin` | `PrimaryPluginBase` entry point; reads solutions from commits/branches (cached per `Tree.Sha`), dispatches to `MutableSolution` for updates. |
| `GitSolutionContent` / `GitSolutionContent.Project` | Read-only projects + consumed packages, independent of any `Repo`/`Branch`. |
| `GitSolution` | `GitSolutionContent` bound to the `Repo`/`Branch` it was read from. |
| `MutableSolution` | Working-folder-only solution used to rewrite package versions in place and to add or remove its projects; handles `.sln` → `.slnx` migration and renaming. |
| `MutableProject` | Working-folder-only `.csproj` whose project and package references can be rewritten or converted into one another. |
| `PackageVersionMerge` / `IPackageVersionResolver` | Creates a merge commit (objects only) whose package version conflicts are aligned on both sides with the resolver's answer; any other conflict fails. |
| `CommonSolution` | Internal shared walker: resolves `.slnx` `<Project>` entries and `Directory.*.props` files. |
| `INormalizedFileProvider` / `TreeFolder` / `CheckedOutFileProvider` / `GitFileInfo` / `FileInfoExtensions` | Uniform read-only file access over either a Git `Tree` or the physical working folder. |
| `IPackageMapping` / `PackageMappingType` / `PackageMappingExtensions` / `PackageMapper` / `BrutalPackageMapper` | Package-id + version → target-version mapping abstraction used for update detection and application. `PackageMappingType` says, per identifier, whether an unmapped version is "leave it alone" or an anomaly. |

## Configuration

None. The plugin never reads `PrimaryPluginContext.Configuration` or any per-`Repo` configuration — there is no
`<ShallowSolution>` element to declare under a World's `<Plugins>`. Its only "configuration" is the implicit
`<RepoName>.slnx` file-naming convention described above.

## Commands and events

None. `ShallowSolutionPlugin` declares no `[CommandPath]` methods and does not subscribe to any `World.Events`
(`FixedLayout`, `PluginInfo`, `Issue`). It is called synchronously, in-process, by whichever plugin holds a reference
to it — it never regenerates or rewrites anything on its own initiative.

## Dependencies

The project only references `CKli.Core` (for `Repo`, `NormalizedPath`, `XmlHelper`, `ProcessRunner`, `SVersion`,
etc.); LibGit2Sharp and `Microsoft.Extensions.FileProviders` come in transitively through it.

```xml
<ItemGroup>
  <ProjectReference Include="..\..\CKli.Core\CKli.Core.csproj" />
</ItemGroup>
```

It is consumed directly (`ProjectReference`) by `CKli.BranchModel.Plugin`, and transitively by everything downstream
of it:

```
CKli.ShallowSolution.Plugin
  └─ CKli.BranchModel.Plugin
       └─ CKli.ArtifactHandler.Plugin
            └─ CKli.VersionTag.Plugin
                 └─ CKli.HotZone.Plugin
                      └─ CKli.Build.Plugin
```
