using CK.Core;
using CK.PerfectEvent;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CKli.VersionTag.Plugin;

public sealed partial class VersionTagPlugin
{
    // The sender lives with the command that raises it.
    readonly PerfectEventSender<VersionDeprecatedEventArgs> _versionDeprecated = new();

    /// <summary>
    /// Raised by "ckli version deprecate" once every "+deprecated" tag it implies has been created or
    /// updated and pushed: the deprecation is public when this is raised.
    /// <para>
    /// Each listener chooses its own handler kind - <see cref="PerfectEvent{T}.Sync"/>,
    /// <see cref="PerfectEvent{T}.Async"/> or <see cref="PerfectEvent{T}.ParallelAsync"/>. This is why
    /// <see cref="DeprecateVersion"/> is asynchronous: raising a PerfectEvent is always awaited.
    /// </para>
    /// <para>
    /// A handler that throws fails the command. Re-running the deprecation is harmless, so failing is the
    /// honest outcome: the tags are pushed but whatever mirrors them is not up to date.
    /// </para>
    /// </summary>
    public PerfectEvent<VersionDeprecatedEventArgs> VersionDeprecated => _versionDeprecated.PerfectEvent;

    readonly PerfectEventSender<VersionDeprecatedEventArgs> _versionDeprecationPreview = new();

    /// <summary>
    /// Raised by a "--dry-run" deprecation instead of <see cref="VersionDeprecated"/>: nothing has been written.
    /// A listener changes nothing and describes what it would do with <see cref="VersionDeprecatedEventArgs.AddPreview(string)"/>:
    /// the closing summary of the dry run displays it (<see cref="VersionDeprecatedEventArgs.IsPreview"/> is true).
    /// <para>
    /// This is a distinct event so that a listener of <see cref="VersionDeprecated"/> never mistakes a dry run for
    /// a real deprecation.
    /// </para>
    /// </summary>
    public PerfectEvent<VersionDeprecatedEventArgs> VersionDeprecationPreview => _versionDeprecationPreview.PerfectEvent;

    /// <summary>
    /// Gets or sets the detector of the tombstones: the packages of the <see cref="VersionTagInfo.CurrentStable"/>
    /// that can be deprecated. Without it, no package of the current version can be deprecated.
    /// </summary>
    public ITombstoneDetector? TombstoneDetector { get; set; }

    /// <summary>
    /// Gets the packages of the current version that can't be deprecated: among the <paramref name="packages"/> (empty
    /// for every produced package), the ones that are not already deprecated and are not tombstones.
    /// </summary>
    List<string> GetUndeprecatablePackages( IActivityMonitor monitor, TagCommit current, ImmutableArray<string> packages )
    {
        Throw.DebugAssert( current.BuildContentInfo != null );
        var candidates = packages.IsDefaultOrEmpty ? current.BuildContentInfo.Produced : packages;
        return candidates.Where( p => !(current.DeprecatedInfo?.IsDeprecated( p ) ?? false)
                                      && !(TombstoneDetector?.IsTombstone( monitor, current, p ) ?? false) )
                         .ToList();
    }

    /// <summary>
    /// Deprecates the specified version, or some of its packages.
    /// </summary>
    [Description( """
        [Repo] Deprecates a version tag by ensuring that an associated "+deprecated" tag appears on the same commit and propagates this deprecation to all its downstream packages.
        The tag annotation contains the actual "Expiration" date at which the packages must be unlisted or deleted from any feeds: this must be set thanks to the --immediate flag or --days option.
        With --package, only these packages of the version are deprecated: the propagation follows their consumers only.
        To deprecate a package in every version that produced it, use "ckli package deprecate"; to deprecate every version of a branch, use "ckli branch deprecate".
        """ )]
    [CommandPath( "version deprecate" )]
    public async Task<bool> DeprecateVersion( IActivityMonitor monitor,
                                              CKliEnv context,
                                              [Description("The version of the current repository to deprecate.")]
                                              string version,
                                              [Description("""Appear in the tag annotation. Defaults to "(unspecified)".""")]
                                              string? reason = null,
                                              [Description("Specify the actual deprecation delay in days. This option excludes --immediate.")]
                                              string? days = null,
                                              [Description("Deprecates only these packages produced by the version (the others stay regular).")]
                                              [OptionName( "--package,-p" )]
                                              string[]? package = null,
                                              [Description("Apply the deprecation immediately. This flag excludes --days.")]
                                              bool immediate = false,
                                              [Description("Allow the deprecated tag to already exist and updates it (must not already be expired).")]
                                              bool allowUpdate = false,
                                              [Description("Displays what would be deprecated (the whole propagation) without changing anything.")]
                                              [OptionName( "--dry-run,-d" )]
                                              bool dryRun = false )
    {
        // A package instance ("Id@Version") is not a version of the current repository.
        int idxAt = version.IndexOf( '@' );
        if( idxAt > 0 )
        {
            var id = version.Substring( 0, idxAt );
            monitor.Error( $"""
                '{version}' is a package instance, not a version: 'ckli version deprecate' deprecates a version of the repository it is run from.
                To deprecate only the package '{id}' of this version, run 'ckli version deprecate {version.Substring( idxAt + 1 )} --package {id}' from the folder of the repository that produces it ('ckli package info {id}' tells which one).
                To deprecate the package '{id}' in every version that produced it, use 'ckli package deprecate {id}'.
                """ );
            return false;
        }
        if( !SVersion.TryParse( version, out var v ) )
        {
            var branchHint = _branchModel.BranchNamespace.Find( _branchModel.BranchNamespace.RemoveDevPrefix( version, out _ ) ) != null
                                ? $"{Environment.NewLine}'{version}' is a branch: use 'ckli branch deprecate {version}' to deprecate all its versions."
                                : "";
            monitor.Error( $"Unable to parse version '{version}': {v.ErrorMessage}{branchHint}" );
            return false;
        }
        // Before the actual deprecation that requires no version tag issue on any repository (because deprecation can touch multiple repositories),
        // we check that the version exists and is not a "local/" one.
        var repo = World.GetCurrentRepo( monitor, context );
        if( repo == null )
        {
            return false;
        }
        var info = Get( monitor, repo );
        if( !info.TryGetTagCommit( v, out var tagCommit ) )
        {
            monitor.Error( $"Unable to find version tag 'v{version}'." );
            return false;
        }
        if( tagCommit.Version.IsBuildingOrLocal() )
        {
            monitor.Error( $"Version 'v{version}' has not been published yet." );
            return false;
        }
        // A "--ci.0" is a second name of a release (same commit, same build). When its base is a published version,
        // the base's deprecation covers it. When its base is a "+fake", it is the only published name of the release.
        bool isCI0Name = tagCommit.CI0Version != null && v == tagCommit.CI0Version && v != tagCommit.Version;
        if( isCI0Name && !tagCommit.IsFakeVersion )
        {
            monitor.Error( $"""
                Version 'v{v}' is the '--ci.0' name of 'v{tagCommit.Version}' (same commit, same build).
                Deprecate 'v{tagCommit.Version}': it covers 'v{v}'.
                """ );
            return false;
        }
        if( tagCommit.IsFakeVersion && !isCI0Name )
        {
            var published = tagCommit.CI0Version != null ? $"{Environment.NewLine}Its published name is 'v{tagCommit.CI0Version}'." : "";
            monitor.Error( $"""
                Version 'v{v}' is a '+fake' version.{published}
                You can use 'ckli tag delete' to remove the tag if needed.
                """ );
            return false;
        }
        Throw.DebugAssert( tagCommit.BuildContentInfo != null );
        var packages = ImmutableArray<string>.Empty;
        if( package != null && package.Length > 0 )
        {
            var produced = tagCommit.BuildContentInfo.Produced;
            var b = ImmutableArray.CreateBuilder<string>();
            foreach( var p in package.SelectMany( p => p.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) ) )
            {
                var found = produced.FirstOrDefault( id => id.Equals( p, StringComparison.OrdinalIgnoreCase ) );
                if( found == null )
                {
                    monitor.Error( $"Version 'v{v}' of '{repo.DisplayPath}' didn't produce package '{p}'. It produced: {produced.Concatenate()}." );
                    return false;
                }
                b.Add( found );
            }
            // Deprecating every produced package is deprecating the whole release.
            if( !produced.All( id => b.Contains( id ) ) )
            {
                packages = b.ToImmutable();
            }
        }
        // The current version is the one the consumers use today. Deprecating its packages would leave this
        // repository with nothing usable, so a replacement must be published first: once it is, this version
        // is no longer the current one and this deprecation is allowed. Its tombstones are the exception: they
        // only tell that a package is retired, they must die like the others.
        //
        // This only guards the CREATION of a deprecation. A deprecation is irreversible - only its "when"
        // can be changed - so an already deprecated package of the current version must remain updatable.
        if( info.CurrentStable == tagCommit )
        {
            var blocked = GetUndeprecatablePackages( monitor, tagCommit, packages );
            if( blocked.Count > 0 )
            {
                monitor.Error( $"""
                    Version 'v{v}' is the current version of '{repo.DisplayPath}': its package(s) '{blocked.Concatenate( "', '" )}' cannot be deprecated.
                    Publish a newer version first, or retire them ('ckli project retire') and publish their tombstones.
                    """ );
                return false;
            }
        }
        if( !TryGetDaysDelay( monitor, days, immediate, out int daysDelay ) )
        {
            return false;
        }
        return await DeprecateAsync( monitor, context, [(tagCommit, packages)], reason, daysDelay, allowUpdate, dryRun: dryRun ).ConfigureAwait( false );
    }

    /// <summary>
    /// Deprecates every published instance of a package.
    /// </summary>
    [Description( """
        [World] Deprecates every published version of a package: each version that produced it gets a "+deprecated" tag entry for this package only, and the deprecation propagates to the consumers of the package.
        The current version of the repository that produces it is skipped (it cannot be deprecated). The versions in which the package is already deprecated are skipped unless --allow-update is specified.
        """ )]
    [CommandPath( "package deprecate" )]
    public async Task<bool> DeprecatePackage( IActivityMonitor monitor,
                                              CKliEnv context,
                                              [Description("The package identifier.")]
                                              string packageId,
                                              [Description("""Appear in the tag annotation. Defaults to "(unspecified)".""")]
                                              string? reason = null,
                                              [Description("Specify the actual deprecation delay in days. This option excludes --immediate.")]
                                              string? days = null,
                                              [Description("Apply the deprecation immediately. This flag excludes --days.")]
                                              bool immediate = false,
                                              [Description("Updates the versions in which the package is already deprecated (unless expired).")]
                                              bool allowUpdate = false,
                                              [Description("Displays what would be deprecated (the whole propagation) without changing anything.")]
                                              [OptionName( "--dry-run,-d" )]
                                              bool dryRun = false )
    {
        if( !TryGetDaysDelay( monitor, days, immediate, out int daysDelay ) )
        {
            return false;
        }
        if( !TryGetAllWithoutIssue( monitor, out var allInfos ) )
        {
            return false;
        }
        var roots = new List<(TagCommit, ImmutableArray<string>)>();
        foreach( var info in allInfos )
        {
            foreach( var tc in info.AllTagCommits.OrderByDescending( tc => tc.Version ) )
            {
                if( (tc.IsFakeVersion && tc.CI0Version == null) || tc.IsBuildingOrLocal || tc.BuildContentInfo == null ) continue;
                var id = tc.BuildContentInfo.Produced.FirstOrDefault( id => id.Equals( packageId, StringComparison.OrdinalIgnoreCase ) );
                if( id == null ) continue;
                var packages = tc.BuildContentInfo.Produced.Length == 1 ? ImmutableArray<string>.Empty : [id];
                if( tc.DeprecatedInfo != null && tc.DeprecatedInfo.IsDeprecated( id ) )
                {
                    if( tc.DeprecatedInfo.IsExpired( id ) || !allowUpdate || tc.DeprecatedInfo.FindEntry( packages ) == null )
                    {
                        monitor.Trace( $"Package '{id}' is already deprecated in '{info.Repo.DisplayPath}/v{tc.Version}'." );
                        continue;
                    }
                }
                else if( info.CurrentStable == tc && GetUndeprecatablePackages( monitor, tc, [id] ).Count > 0 )
                {
                    monitor.Info( ScreenType.ScreenTag, $"Skipping 'v{tc.Version}': it is the current version of '{info.Repo.DisplayPath}' and '{id}' is not a tombstone." );
                    continue;
                }
                roots.Add( (tc, packages) );
            }
        }
        if( roots.Count == 0 )
        {
            monitor.Info( ScreenType.ScreenTag, $"No published version of package '{packageId}' to deprecate." );
            return true;
        }
        return await DeprecateAsync( monitor, context, roots, reason, daysDelay, allowUpdate, dryRun: dryRun ).ConfigureAwait( false );
    }

    /// <summary>
    /// Deprecates every published version of a branch's line in every repository of the World.
    /// </summary>
    [Description( """
        [World] Deprecates every published version of a branch's line (its prereleases and their CI builds) in every repository of the World, and propagates these deprecations to all their downstream packages.
        The tag annotations contain the actual "Expiration" date at which the packages must be unlisted or deleted from any feeds: this must be set thanks to the --immediate flag or --days option.
        The versions of the stable branch cannot be deprecated as a whole.
        """ )]
    [CommandPath( "branch deprecate" )]
    public async Task<bool> DeprecateBranch( IActivityMonitor monitor,
                                             CKliEnv context,
                                             [Description("""The branch name (e.g. "dev/alpha" or "alpha").""")]
                                             string branchName,
                                             [Description("""Appear in the tag annotation. Defaults to "(unspecified)".""")]
                                             string? reason = null,
                                             [Description("Specify the actual deprecation delay in days. This option excludes --immediate.")]
                                             string? days = null,
                                             [Description("Apply the deprecation immediately. This flag excludes --days.")]
                                             bool immediate = false,
                                             [Description("Allow the deprecated tags to already exist and updates them (must not already be expired).")]
                                             bool allowUpdate = false,
                                             [Description("Displays what would be deprecated (the whole propagation) without changing anything.")]
                                             [OptionName( "--dry-run,-d" )]
                                             bool dryRun = false )
    {
        var ns = _branchModel.BranchNamespace;
        var name = ns.RemoveDevPrefix( branchName, out _ );
        var branch = ns.Find( name );
        if( branch != null )
        {
            return await DeprecateBranchAsync( monitor, context, branch.Name, branch.VersionKind, branch.Match, reason, days, immediate, allowUpdate, dryRun ).ConfigureAwait( false );
        }
        // A branch that is not opened (it has been closed or discarded, or has never been opened here) can still
        // have published versions: its line is enough to find them ("explo/name" or "alpha".."zulu").
        var ltsName = World.Name.LTSName;
        if( ltsName != null && name.Length > ltsName.Length + 1 && name.StartsWith( ltsName, StringComparison.Ordinal ) && name[ltsName.Length] == '/' )
        {
            name = name.Substring( ltsName.Length + 1 );
        }
        if( !BranchModel.Plugin.BranchName.TryParseBranchName( monitor, name, out var csPrerelease ) )
        {
            return false;
        }
        string exploName = csPrerelease == CSVersionKind.None ? name.Substring( 6 ) : "";
        var kind = csPrerelease == CSVersionKind.None ? CSVersionKind.Exploratory : csPrerelease;
        bool Match( SVersion v ) => kind == CSVersionKind.Exploratory
                                        ? v.VersionKind == CSVersionKind.Exploratory && v.ExploratoryName.Equals( exploName, StringComparison.Ordinal )
                                        : v.VersionKind == kind;
        monitor.Info( ScreenType.ScreenTag, $"Branch '{WorldName.EnsureLTSPrefix( ltsName, name )}' is not opened: deprecating the published versions of its line." );
        return await DeprecateBranchAsync( monitor, context, WorldName.EnsureLTSPrefix( ltsName, name ), kind, Match, reason, days, immediate, allowUpdate, dryRun ).ConfigureAwait( false );
    }

    async Task<bool> DeprecateBranchAsync( IActivityMonitor monitor,
                                           CKliEnv context,
                                           string branchName,
                                           CSVersionKind versionKind,
                                           Func<SVersion, bool> match,
                                           string? reason,
                                           string? days,
                                           bool immediate,
                                           bool allowUpdate,
                                           bool dryRun )
    {
        if( versionKind == CSVersionKind.Stable )
        {
            monitor.Error( $"""
                Branch '{branchName}' is the stable branch: its versions can't be deprecated as a whole (the current versions can't be deprecated).
                Deprecate versions ('ckli version deprecate <version>') or packages ('ckli package deprecate <package>').
                """ );
            return false;
        }
        if( !TryGetDaysDelay( monitor, days, immediate, out int daysDelay )
            || !TryGetAllWithoutIssue( monitor, out var allInfos ) )
        {
            return false;
        }
        var roots = new List<(TagCommit, ImmutableArray<string>)>();
        foreach( var info in allInfos )
        {
            foreach( var tc in info.AllTagCommits.OrderByDescending( tc => tc.Version ) )
            {
                if( (tc.IsFakeVersion && tc.CI0Version == null) || tc.IsBuildingOrLocal || tc.BuildContentInfo == null ) continue;
                // A release whose base is a "+fake" is published under its "--ci.0" name.
                var v = tc.IsFakeVersion ? tc.CI0Version! : tc.Version.SetBuildMetaData( null );
                if( !match( v ) || info.CurrentStable == tc ) continue;
                if( tc.IsDeprecatedVersion && (!allowUpdate || tc.DeprecatedInfo!.HasExpired || tc.DeprecatedInfo.FindEntry( [] ) == null) )
                {
                    monitor.Trace( $"'{info.Repo.DisplayPath}/v{v}' is already deprecated." );
                    continue;
                }
                roots.Add( (tc, ImmutableArray<string>.Empty) );
            }
        }
        if( roots.Count == 0 )
        {
            monitor.Info( ScreenType.ScreenTag, $"No published version of branch '{branchName}' to deprecate." );
            return true;
        }
        monitor.Info( ScreenType.ScreenTag, $"{(dryRun ? "Would deprecate" : "Deprecating")} {roots.Count} version(s) of branch '{branchName}'." );
        return await DeprecateAsync( monitor, context, roots, reason, daysDelay, allowUpdate, dryRun: dryRun ).ConfigureAwait( false );
    }

    static bool TryGetDaysDelay( IActivityMonitor monitor, string? days, bool immediate, out int daysDelay )
    {
        daysDelay = -1;
        if( immediate )
        {
            if( days != null )
            {
                monitor.Error( "Flag --immediate and option --days cannot be specified at the same time." );
                return false;
            }
            daysDelay = 0;
        }
        else if( days != null )
        {
            if( !int.TryParse( days, out daysDelay ) || daysDelay <= 0 )
            {
                monitor.Error( "Invalid --days. Must be a positive integer." );
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Deprecates the roots (a release and the packages to deprecate in it, empty for the whole release),
    /// propagates the deprecations, pushes the tags and raises <see cref="VersionDeprecated"/>.
    /// </summary>
    async Task<bool> DeprecateAsync( IActivityMonitor monitor,
                                     CKliEnv context,
                                     IReadOnlyList<(TagCommit TagCommit, ImmutableArray<string> Packages)> roots,
                                     string? reason,
                                     int daysDelay,
                                     bool allowUpdate,
                                     IReadOnlyDictionary<TagCommit, string>? rootReasons = null,
                                     bool dryRun = false )
    {
        // Now, lets start by building the version database.
        var releaseDatabase = EnsureDatabase( monitor );
        if( releaseDatabase == null )
        {
            return false;
        }
        // "visited" is what the propagation reached: a release with no version tag left, or a "+fake" one,
        // is added to it but is NOT deprecated (the propagation stops there with a warning). Only the
        // releases that actually carry a "+deprecated" tag can be mirrored, hence this second collection.
        var visited = new HashSet<RepoReleaseInfo>();
        var deprecated = new List<(RepoReleaseInfo Release, ImmutableArray<string> Packages)>();
        DeprecationEntry? firstEntry = null;
        bool success = true;
        foreach( var (tagCommit, packages) in roots )
        {
            // A release whose base is a "+fake" is its "--ci.0".
            var releaseInfo = releaseDatabase.GetReleaseInfo( monitor, tagCommit, ci0version: tagCommit.IsFakeVersion );
            // A root may have been reached by the propagation from a previous root (a CI build of a deprecated version).
            if( !visited.Add( releaseInfo ) )
            {
                continue;
            }
            // Ensures that:
            //  - The +deprecated tag exists in this repo (creates or updates it).
            //  - And that it appears in the PersistentDeferredPushRefSpecs ("+refs/tags/...").
            //  - And if the release is dead, the version tag appears in the PersistentDeferredPushRefSpecs (in order to remove it ":refs/tags/...").
            // These are persistent: the deprecation is locally complete, if the push below fails, the next push publishes it.
            var entry = EnsureRootDeprecatedTag( monitor, tagCommit, packages, rootReasons?.GetValueOrDefault( tagCommit ) ?? reason, daysDelay, allowUpdate, dryRun );
            if( entry == null )
            {
                success = false;
                break;
            }
            firstEntry ??= entry;
            deprecated.Add( (releaseInfo, packages) );
            success &= EnsureImpliedDeprecatedTag( monitor,
                                                   releaseInfo,
                                                   packages,
                                                   visited,
                                                   deprecated,
                                                   path: [ToPathText( releaseInfo, packages )],
                                                   entry.DaysDelay,
                                                   entry.Expiration,
                                                   dryRun );
        }
        if( dryRun )
        {
            // Nothing has been written: nothing to push, to mirror or to clean. The listeners describe what they would do.
            List<string>? previews = null;
            if( firstEntry != null )
            {
                var e = new VersionDeprecatedEventArgs( monitor, context, World, firstEntry, [.. deprecated], isPreview: true );
                success &= await _versionDeprecationPreview.SafeRaiseAsync( monitor, e ).ConfigureAwait( false );
                previews = e.Previews;
            }
            var feedPackages = CountFeedPackages( monitor, deprecated, out var feedNames );
            DisplayDryRunSummary( monitor, firstEntry, deprecated, visited.Count - deprecated.Count, success, feedPackages, feedNames, previews );
            return success;
        }
        bool pushed = true;
        using( monitor.OpenInfo( $"Pushing tags creation (and suppression if any) to remote origin repositories." ) )
        {
            foreach( var r in visited.Select( r => r.Repo ).Distinct() )
            {
                pushed &= r.GitRepository.PushTags( monitor, [] );
            }
        }
        success &= pushed;
        bool mirrored = true;
        if( firstEntry != null )
        {
            // The deprecation is now public: whatever mirrors it can be updated.
            var e = new VersionDeprecatedEventArgs( monitor, context, World, firstEntry, [.. deprecated] );
            mirrored = await _versionDeprecated.SafeRaiseAsync( monitor, e ).ConfigureAwait( false );
            success &= mirrored;
        }
        DisplayDeprecationSummary( monitor, firstEntry, deprecated, visited.Count - deprecated.Count, success, pushed, mirrored );
        // An immediate deprecation is cleaned now (the profiles have been handled by the event).
        if( success && firstEntry != null && firstEntry.HasExpired )
        {
            success = await CleanupAsync( monitor,
                                          context,
                                          deprecated.Select( d => d.Release.TagCommit ).Distinct(),
                                          dryRun: false,
                                          raiseEvent: false ).ConfigureAwait( false );
        }
        return success;
    }

    // The closing summary of a deprecation: what has been done and what's left to do. The cleanup of an immediate
    // deprecation displays its own summary.
    static void DisplayDeprecationSummary( IActivityMonitor monitor,
                                           DeprecationEntry? firstEntry,
                                           List<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> deprecated,
                                           int stoppedCount,
                                           bool success,
                                           bool pushed,
                                           bool mirrored )
    {
        if( firstEntry == null )
        {
            if( !success ) monitor.Warn( ScreenType.ScreenTag, "Deprecation: nothing has been deprecated." );
            return;
        }
        var b = new StringBuilder();
        int repoCount = deprecated.Select( d => d.Release.Repo ).Distinct().Count();
        b.Append( $"Deprecation: {deprecated.Count} release(s) in {repoCount} repositor{(repoCount > 1 ? "ies" : "y")} deprecated" );
        if( firstEntry.HasExpired )
        {
            b.Append( ", already expired: their version tags have been removed." );
        }
        else
        {
            b.Append( $", expiring on {firstEntry.Expiration:yyyy-MM-dd}: 'ckli version cleanup' (or a publication) cleans them from then." );
        }
        AppendReleasesPerRepository( b, deprecated );
        if( stoppedCount > 0 )
        {
            b.AppendLine().Append( $"  - The propagation stopped at {stoppedCount} release(s) that can't be deprecated (see the warnings above)." );
        }
        if( !pushed )
        {
            b.AppendLine().Append( "  - The tags have not all been pushed: they are saved locally and 'ckli push' pushes them." );
        }
        if( !mirrored )
        {
            b.AppendLine().Append( "  - Updating what mirrors the deprecation (the published profiles) failed (see the errors above)." );
        }
        if( firstEntry.HasExpired )
        {
            b.AppendLine().Append( success
                                    ? "  - Cleaning them now: their packages are deleted from the feeds."
                                    : "  - They are not cleaned now: fix the errors, then run 'ckli version cleanup'." );
        }
        if( success ) monitor.Info( ScreenType.ScreenTag, b.ToString() );
        else monitor.Warn( ScreenType.ScreenTag, b.ToString() );
    }

    // The closing summary of a dry run: the releases per repository, the package versions that would leave
    // the feeds and what the listeners (the published profiles) would do.
    static void DisplayDryRunSummary( IActivityMonitor monitor,
                                      DeprecationEntry? firstEntry,
                                      List<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> deprecated,
                                      int stoppedCount,
                                      bool success,
                                      int feedPackages,
                                      List<string> feedNames,
                                      List<string>? previews )
    {
        if( firstEntry == null )
        {
            if( !success ) monitor.Warn( ScreenType.ScreenTag, "Dry run: nothing would be deprecated." );
            return;
        }
        var b = new StringBuilder();
        var byRepo = deprecated.GroupBy( d => d.Release.Repo ).ToList();
        b.Append( $"Dry run: {deprecated.Count} release(s) in {byRepo.Count} repositor{(byRepo.Count > 1 ? "ies" : "y")} would be deprecated" );
        b.Append( firstEntry.HasExpired
                    ? ", already expired: their version tags would be removed."
                    : $", expiring on {firstEntry.Expiration:yyyy-MM-dd}." );
        AppendReleasesPerRepository( b, deprecated );
        if( stoppedCount > 0 )
        {
            b.AppendLine().Append( $"  - The propagation would stop at {stoppedCount} release(s) that can't be deprecated (see the warnings above)." );
        }
        b.AppendLine().Append( feedPackages == 0
                                ? "  - No package version would be removed from the feeds."
                                : $"  - {feedPackages} package version(s) would be removed from {feedNames.Concatenate()}"
                                  + (firstEntry.HasExpired ? " now." : $" on expiration ({firstEntry.Expiration:yyyy-MM-dd})." ) );
        if( previews != null )
        {
            foreach( var p in previews ) b.AppendLine().Append( "  - " ).Append( p );
        }
        b.AppendLine().Append( "Nothing has been changed." );
        if( success ) monitor.Info( ScreenType.ScreenTag, b.ToString() );
        else monitor.Warn( ScreenType.ScreenTag, b.ToString() );
    }

    // One line per repository: "  Repo/Path: v1.0.0, v1.0.1 (PackageA)".
    static void AppendReleasesPerRepository( StringBuilder b, List<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> deprecated )
    {
        foreach( var g in deprecated.GroupBy( d => d.Release.Repo ).OrderBy( g => g.Key.DisplayPath.Path, StringComparer.Ordinal ) )
        {
            b.AppendLine().Append( $"  {g.Key.DisplayPath}: " )
             .Append( g.Select( d => d.Packages.IsDefaultOrEmpty ? $"v{d.Release.Version}" : $"v{d.Release.Version} ({d.Packages.Concatenate()})" ).Concatenate() );
        }
    }

    // Counts the package versions that the cleanup of the deprecated releases deletes from the feeds (the immutable
    // feeds keep theirs) and collects the names of these feeds.
    int CountFeedPackages( IActivityMonitor monitor,
                           List<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> deprecated,
                           out List<string> feedNames )
    {
        feedNames = new List<string>();
        if( deprecated.Count == 0 || !_artifactHandlerPlugin.GetConfiguredNuGetFeeds( monitor, out var feeds ) ) return 0;
        int count = 0;
        foreach( var (release, packages) in deprecated )
        {
            int packageCount = packages.IsDefaultOrEmpty ? release.Content.Produced.Length : packages.Length;
            var names = GetPublishedNames( release.TagCommit );
            foreach( var f in feeds )
            {
                if( f.IsImmutable ) continue;
                int n = packageCount * names.Count( v => f.CanPush( v.VersionKind, v.IsCI ) );
                if( n == 0 ) continue;
                count += n;
                if( !feedNames.Contains( f.Name ) ) feedNames.Add( f.Name );
            }
        }
        return count;
    }

    static string ToPathText( RepoReleaseInfo r, ImmutableArray<string> packages )
    {
        var s = $"{r.Repo.DisplayPath}/{r.Version}";
        return packages.IsDefaultOrEmpty ? s : $"{s} ({packages.Concatenate()})";
    }

    /// <summary>
    /// Ensures the entry of the root of a deprecation for the packages (empty for the whole release): creates it
    /// or updates it (--allow-update). Returns the entry that drives the propagation, null on error.
    /// </summary>
    internal static DeprecationEntry? EnsureRootDeprecatedTag( IActivityMonitor monitor,
                                                               TagCommit existing,
                                                               ImmutableArray<string> packages,
                                                               string? reason,
                                                               int daysDelay,
                                                               bool allowUpdate,
                                                               bool dryRun = false )
    {
        Throw.DebugAssert( "We used GetWithoutIssue and existing is not a +fake.", existing.BuildContentInfo != null );
        var info = existing.DeprecatedInfo;
        var entry = info?.FindEntry( packages );
        var what = packages.IsDefaultOrEmpty ? $"'v{existing.Version}'" : $"Package(s) '{packages.Concatenate( "', '" )}' of 'v{existing.Version}'";
        // Normalize empty reason to null.
        reason = string.IsNullOrWhiteSpace( reason ) ? null : reason;
        if( entry == null )
        {
            if( daysDelay == -1 )
            {
                monitor.Error( "To create a new deprecation tag, flag --immediate or option --days must be specified." );
                return null;
            }
            entry = new DeprecationEntry( DateOnly.FromDateTime( DateTime.UtcNow.AddDays( daysDelay ) ),
                                          daysDelay,
                                          reason ?? DeprecatedTagInfo.UnspecifiedReason,
                                          packages );
        }
        else
        {
            if( entry.HasExpired )
            {
                monitor.Warn( $"""
                {what} has already expired:
                {existing.DeprecatedTag?.Annotation?.Message}

                """ );
                return entry;
            }
            if( !allowUpdate )
            {
                monitor.Error( $"""
                    {what} is already deprecated in 'v{existing.Version}':
                    {existing.DeprecatedTag?.Annotation?.Message}

                    Use --allow-update to update it.
                    """ );
                return null;
            }
            if( daysDelay == -1 && reason == null )
            {
                monitor.Error( $"""
                    To update the deprecation of {what}, at least --immediate, --days and/or --reason must be specified.
                    """ );
                return null;
            }
            var newExpiration = daysDelay != -1
                                    ? DateOnly.FromDateTime( DateTime.UtcNow.AddDays( daysDelay ) )
                                    : entry.Expiration;
            if( newExpiration == entry.Expiration && (reason == null || reason == entry.Reason) )
            {
                return entry;
            }
            entry = new DeprecationEntry( newExpiration,
                                          daysDelay != -1 ? daysDelay : entry.DaysDelay,
                                          reason ?? entry.Reason,
                                          packages );
        }
        var newInfo = info?.SetEntry( entry ) ?? new DeprecatedTagInfo( existing.BuildContentInfo, [entry] );
        return WriteDeprecatedTag( monitor, existing, newInfo, dryRun ) ? entry : null;
    }

    /// <summary>
    /// Writes (creates or updates) the "+deprecated" tag of a release and, when the release is dead, removes its
    /// regular version tag. Both are pushed by the persistent deferred push ref specs.
    /// </summary>
    static bool WriteDeprecatedTag( IActivityMonitor monitor, TagCommit existing, DeprecatedTagInfo info, bool dryRun = false )
    {
        var repo = existing.Repo;
        bool isNew = existing.DeprecatedTag == null;
        // A release whose base is a "+fake" is published under its "--ci.0" name only.
        var name = existing.DeprecatedTag?.FriendlyName
                   ?? (existing.IsFakeVersion ? $"v{existing.CI0Version}+deprecated" : $"v{existing.Version}+deprecated");
        if( dryRun )
        {
            // Nothing is written: the propagation doesn't read back what it writes (it never visits a release twice).
            var expired = info.HasExpired ? " (expired: its version tags would be removed)" : "";
            // The dry run summary groups the releases per repository: this is only logged.
            monitor.Info( $"Would {(isNew ? "create" : "update")} '{name}' in '{repo.DisplayPath}'{expired}." );
            return true;
        }
        var tag = repo.GitRepository.Repository.Tags.Add( name,
                                                          existing.Commit,
                                                          repo.GitRepository.Committer,
                                                          info.ToString(),
                                                          allowOverwrite: true );
        existing.UpdateDeprecation( tag, info );
        if( !repo.GitRepository.AddPersistentDeferredPushRefSpecs( monitor, [$"+refs/tags/{name}"] ) )
        {
            return false;
        }
        if( info.HasExpired )
        {
            // The regular names of the release: its version (unless it is a "+fake") and its "--ci.0".
            var names = new List<string>();
            if( !existing.IsFakeVersion )
            {
                var n = existing.Version.SetBuildMetaData( null ).ToString();
                names.Add( n );
                names.Add( 'v' + n );
            }
            if( existing.CI0Version != null )
            {
                var n = existing.CI0Version.ToString();
                names.Add( n );
                names.Add( 'v' + n );
            }
            monitor.Info( $"Deprecation tag expired. Removing '{names.Where( n => n[0] == 'v' ).Concatenate( "', '" )}' tag (from local and remote) in '{repo.DisplayPath}'." );
            var localTags = repo.GitRepository.Repository.Tags;
            foreach( var n in names )
            {
                if( localTags[n] != null )
                {
                    localTags.Remove( n );
                }
            }
            return repo.GitRepository.AddPersistentDeferredPushRefSpecs( monitor, names.Select( n => $":refs/tags/{n}" ).ToArray() );
        }
        // The deprecation summary groups the releases per repository: this is only logged.
        monitor.Info( $"Version tag '{name}' has been {(isNew ? "created" : "updated")} in '{repo.DisplayPath}'." );
        return true;
    }

    bool EnsureImpliedDeprecatedTag( IActivityMonitor monitor,
                                     RepoReleaseInfo origin,
                                     ImmutableArray<string> originPackages,
                                     HashSet<RepoReleaseInfo> visited,
                                     List<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> deprecated,
                                     List<string> path,
                                     int daysDelay,
                                     DateOnly expiration,
                                     bool dryRun )
    {
        // The "--ci.0" name of the release is the same build: its consumers are reached too.
        var tc = origin.TagCommit;
        if( tc.CI0Version != null && origin.Version != tc.CI0Version && _releaseDatabase != null )
        {
            var ci0 = _releaseDatabase.GetReleaseInfo( monitor, tc, ci0version: true );
            if( visited.Add( ci0 ) )
            {
                deprecated.Add( (ci0, originPackages) );
                path.Add( ToPathText( ci0, originPackages ) );
                if( !EnsureImpliedDeprecatedTag( monitor, ci0, originPackages, visited, deprecated, path, daysDelay, expiration, dryRun ) ) return false;
                path.RemoveAt( path.Count - 1 );
            }
        }
        // The CI builds of the deprecated version are deprecated with it ("v1.0.1" covers "v1.0.1--ci.*"),
        // for the same packages.
        foreach( var ci in GetCoveredCIReleases( monitor, origin ) )
        {
            var packages = originPackages.IsDefaultOrEmpty
                            ? originPackages
                            : originPackages.Where( p => ci.Content.Produced.Contains( p, StringComparer.OrdinalIgnoreCase ) ).ToImmutableArray();
            if( packages.IsEmpty && !originPackages.IsDefaultOrEmpty ) continue;
            if( !DeprecateImpact( monitor, ci, packages, visited, deprecated, path, daysDelay, expiration, dryRun ) ) return false;
        }
        // The consumers of the deprecated packages are deprecated as a whole: their content doesn't say which of
        // their own packages use the deprecated ones.
        foreach( var impact in origin.GetDirectConsumers( monitor, originPackages ) )
        {
            if( !DeprecateImpact( monitor, impact, ImmutableArray<string>.Empty, visited, deprecated, path, daysDelay, expiration, dryRun ) ) return false;
        }
        return true;
    }

    bool DeprecateImpact( IActivityMonitor monitor,
                          RepoReleaseInfo impact,
                          ImmutableArray<string> packages,
                          HashSet<RepoReleaseInfo> visited,
                          List<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> deprecated,
                          List<string> path,
                          int daysDelay,
                          DateOnly expiration,
                          bool dryRun )
    {
        if( !visited.Add( impact ) )
        {
            return true;
        }
        var versionInfo = Get( monitor, impact.Repo );
        Throw.DebugAssert( "No version issue on any repo.", !versionInfo.HasIssue );
        if( !versionInfo.TryGetTagCommit( impact.Version, out var tagCommit ) )
        {
            monitor.Warn( $"""
                Version tag 'v{impact.Version}' in '{impact.Repo.DisplayPath}' not found.
                {StoppingDeprecationMessage( monitor, impact )}
                """ );
            return true;
        }
        if( tagCommit.IsFakeVersion && tagCommit.CI0Version != null && impact.Version != tagCommit.CI0Version )
        {
            // The release of a "+fake" base is published under its "--ci.0" name.
            Throw.DebugAssert( _releaseDatabase != null );
            impact = _releaseDatabase.GetReleaseInfo( monitor, tagCommit, ci0version: true );
            if( !visited.Add( impact ) ) return true;
        }
        if( tagCommit.IsFakeVersion && tagCommit.CI0Version == null )
        {
            monitor.Warn( $"""
                Tag 'v{impact.Version}' in '{impact.Repo.DisplayPath}' is a +fake one.
                {StoppingDeprecationMessage( monitor, impact )}
                """ );
            return true;
        }
        if( versionInfo.CurrentStable == tagCommit && GetUndeprecatablePackages( monitor, tagCommit, packages ).Count > 0 )
        {
            // Same rule as the root of the deprecation (see DeprecateVersion): the version this
            // repository currently offers to its own consumers cannot be taken away from it (unless it only
            // produced tombstones). The deprecation stops here rather than silently killing it - the
            // repository must publish a replacement first, and the propagation can then be replayed.
            monitor.Warn( $"""
                Version 'v{impact.Version}' is the current version of '{impact.Repo.DisplayPath}': it cannot be deprecated.
                {StoppingDeprecationMessage( monitor, impact )}
                """ );
            return true;
        }
        Throw.DebugAssert( "We used GetWithoutIssue and tagCommit is not a +fake.", tagCommit.BuildContentInfo != null );
        // Tag exists, is not a fake one and is not the alive version: it may already be deprecated.
        var tagInfo = tagCommit.DeprecatedInfo;
        var existingEntry = tagInfo?.FindEntry( packages );
        if( existingEntry != null )
        {
            // If the existing deprecation is planned but later than the
            // current one: the earlier obviously wins.
            if( existingEntry.Expiration > expiration
                && !WriteDeprecatedTag( monitor,
                                        tagCommit,
                                        tagInfo!.SetEntry( new DeprecationEntry( expiration, existingEntry.DaysDelay, existingEntry.Reason, packages ) ),
                                        dryRun ) )
            {
                return false;
            }
            // Even if this one is already deprecated, continue the propagation.
        }
        else
        {
            var reason = "Deprecated by " + string.Join( " <- ", Enumerable.Reverse( path ) );
            var entry = new DeprecationEntry( expiration, daysDelay < 0 ? 0 : daysDelay, reason, packages );
            if( !WriteDeprecatedTag( monitor,
                                     tagCommit,
                                     tagInfo?.SetEntry( entry ) ?? new DeprecatedTagInfo( tagCommit.BuildContentInfo, [entry] ),
                                     dryRun ) )
            {
                return false;
            }
        }
        deprecated.Add( (impact, packages) );
        path.Add( ToPathText( impact, packages ) );
        if( !EnsureImpliedDeprecatedTag( monitor, impact, packages, visited, deprecated, path, daysDelay, expiration, dryRun ) )
        {
            return false;
        }
        path.RemoveAt( path.Count - 1 );
        return true;

        static string StoppingDeprecationMessage( IActivityMonitor monitor, RepoReleaseInfo i )
        {
            return $"Stopping deprecation propagation on '{i}' and its direct consumers ('{i.GetDirectConsumers( monitor ).Select( i => i.ToString() ).Concatenate( "', '" )}').";
        }
    }

    /// <summary>
    /// Gets the CI releases of the <paramref name="origin"/>'s repository that the origin's version covers: the CI
    /// builds that preceded it ("v1.0.1" covers "v1.0.1--ci.*", "v2.0.0-alpha.1" covers "v2.0.0-alpha.1.ci.*").
    /// A CI release covers nothing.
    /// </summary>
    IEnumerable<RepoReleaseInfo> GetCoveredCIReleases( IActivityMonitor monitor, RepoReleaseInfo origin )
    {
        var v = origin.Version.SetBuildMetaData( null );
        if( v.IsCI || !v.IsCSVersion || _releaseDatabase == null )
        {
            return [];
        }
        var versionInfo = Get( monitor, origin.Repo );
        return versionInfo.AllTagCommits
                          .Where( tc => tc.Version.IsCI
                                        && tc.Version.IsCSVersion
                                        && !tc.IsFakeVersion
                                        && !tc.IsBuildingOrLocal
                                        && tc.BuildContentInfo != null
                                        && tc.Version.SetBuildMetaData( null ).SetCINumber( -1, impactStablePatchNumber: false ) == v )
                          .Select( tc => _releaseDatabase.GetReleaseInfo( monitor, tc ) )
                          .ToList();
    }

}
