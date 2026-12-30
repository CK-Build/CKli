using CK.Core;
using CKli.BranchModel.Plugin;
using CKli.Core;
using CKli.VersionTag.Plugin;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CKli.HotZone.Plugin;

// "ckli branch merge" is implemented by the BranchModel plugin (see BranchModelPlugin.MergeBranch). This handles what requires
// the versions: the resolver of the target's package versions, the fix that can be merged (a "fix/" branch or a published
// fix version) and the starting versions ("+fake") that the target inherits.
public sealed partial class HotZonePlugin
{
    /// <summary>
    /// Merges once a branch, or a fix, into another branch.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The minimal context.</param>
    /// <param name="source">The branch, "fix/" branch or fix version to merge.</param>
    /// <param name="into">The target branch. By default, the currently checked out branch.</param>
    /// <param name="all">Consider all the Repos of the current World (even if current path is in a Repo).</param>
    /// <param name="dryRun">True to only display what the merge would do.</param>
    /// <returns>True on success, false on error.</returns>
    [Description( """
        [Folders] Merges once a branch into another one that is not its child: the source stays opened and nothing is recorded
        in the branch model. The merge goes into the "dev/" branch of the target, that is created if needed.
        The source is an opened branch or, from a single repository, a fix to port: a "fix/vMajor.Minor" branch or a published
        fix version (like "v1.2.4").
        The upstreams whose versions of the source are consumed are also merged. The references to the packages of the World
        are always set to the versions of the target: build it to produce its own versions.
        When conflicts remain, the merge is left in progress in the working folder: resolve them, commit the merge and
        run the command again if other repositories remain.
        With --dry-run, nothing is merged: what the merge would do is displayed and the command fails when it would fail.
        To synchronize a branch with its parent, use "ckli branch sync". To merge a branch into its parent and remove it, use
        "ckli branch close".
        """ )]
    [CommandPath( "branch merge" )]
    public bool BranchMerge( IActivityMonitor monitor,
                             CKliEnv context,
                             [Description( "Branch name, \"fix/vMajor.Minor\" branch or fix version to merge." )]
                             string source,
                             [Description( "Target branch name. Defaults to the currently checked out branch." )]
                             [OptionName( "--into" )]
                             string? into = null,
                             [Description( "Consider all the Repos of the current World (even if current path is in a Repo)." )]
                             bool all = false,
                             [Description( "Displays what the merge would do without merging anything." )]
                             [OptionName( "--dry-run,-d" )]
                             bool dryRun = false )
    {
        if( !TryCreateFixSource( monitor, context, source, all, out var fix ) ) return false;
        return _branchModel.MergeBranch( monitor, context, source, into, all, fix, CreateVersionResolverProvider(), OnMerging, dryRun );

        void OnMerging( HotBranch target, Commit tip, Commit merged )
        {
            var info = _versionTag.Get( monitor, target.Repo );
            if( info.HasIssue ) return;
            var git = target.Repo.GitRepository.Repository;
            // The greatest one is the starting version (see TagCommitTree.Base).
            var fake = info.BranchFakes.Where( f => f.Version > info.HotZone!.LastStable.Version
                                                    && VersionTagInfo.IsAncestorOrSelf( git, f.Commit, merged )
                                                    && !VersionTagInfo.IsAncestorOrSelf( git, f.Commit, tip ) )
                                       .MaxBy( f => f.Version );
            if( fake != null )
            {
                monitor.Info( ScreenType.ScreenTag,
                              $"'{target.BranchName.Name}' {(dryRun ? "would inherit" : "inherits")} the starting version '{fake.Version.ParsedText}' in '{target.Repo.DisplayPath}'." );
            }
        }
    }

    // Outputs a null source when the name is not a fix: it must be a branch of the branch model.
    bool TryCreateFixSource( IActivityMonitor monitor, CKliEnv context, string source, bool all, out FixMergeSource? fix )
    {
        fix = null;
        var name = source;
        var ltsName = World.Name.LTSName;
        if( ltsName != null && name.StartsWith( ltsName + '/', StringComparison.Ordinal ) ) name = name.Substring( ltsName.Length + 1 );
        SVersion? version = null;
        if( BranchModelPlugin.TryParseBranchFixName( name, out var major, out var minor ) )
        {
            name = ltsName != null ? $"{ltsName}/fix/v{major}.{minor}" : $"fix/v{major}.{minor}";
        }
        else if( !SVersion.TryParse( name, out version ) )
        {
            return true;
        }
        // The same "fix/v1.0" or "v1.0.1" can exist in unrelated repositories: like "fix start", this starts from one of them.
        var scope = World.GetAllDefinedRepo( monitor, context.CurrentDirectory, allowEmpty: false );
        if( scope == null ) return false;
        if( all || scope.Count != 1 )
        {
            monitor.Error( $"The fix '{source}' must be merged from its repository (the upstreams that are fixed with it are also merged)." );
            return false;
        }
        fix = new FixMergeSource( this, name, version );
        return true;
    }

    /// <summary>
    /// The source is a fix: a "fix/" branch or a published version, because "ckli fix publish" deletes the "fix/" branches. Its
    /// upstreams are the ones whose consumed version has been produced by a commit that the target doesn't contain.
    /// </summary>
    sealed class FixMergeSource( HotZonePlugin plugin, string branchName, SVersion? version ) : IMergeSourceProvider
    {
        public bool TryGetSource( IActivityMonitor monitor, Repo repo, out MergeSource? source )
        {
            source = null;
            if( version == null )
            {
                var b = repo.GitRepository.GetBranch( monitor, branchName, CK.Core.LogLevel.None );
                if( b == null )
                {
                    monitor.Error( $"""
                        Branch '{branchName}' doesn't exist in '{repo.DisplayPath}'.
                        If the fix has been published, use its version (like 'v1.2.4'): 'ckli fix publish' deletes the "fix/" branches.
                        """ );
                    return false;
                }
                source = new MergeSource( b.Tip, $"branch '{b.FriendlyName}'", b );
                return true;
            }
            var info = plugin._versionTag.GetWithoutIssue( monitor, repo, "merging a fix" );
            if( info == null ) return false;
            if( !info.TryGetTagCommit( version, out var tc ) || !tc.Version.IsStable || !tc.IsRegularVersion || tc.IsBuildingOrLocal )
            {
                monitor.Error( $"'{version.ParsedText}' is not a published stable version of '{repo.DisplayPath}'." );
                return false;
            }
            var lastStable = info.HotZone!.LastStable;
            if( tc.Version >= lastStable.Version )
            {
                monitor.Error( $"""
                    Version '{tc.Version.ParsedText}' of '{repo.DisplayPath}' is not a fix: the last stable version is '{lastStable.Version.ParsedText}'.
                    Use 'ckli branch sync' to synchronize a branch with its parent.
                    """ );
                return false;
            }
            source = CreateSource( tc );
            return true;
        }

        static MergeSource CreateSource( TagCommit tc ) => new MergeSource( tc.Commit, $"version 'v{tc.Version}'" );

        public bool TryGetUpstreams( IActivityMonitor monitor,
                                     Repo repo,
                                     MergeSource source,
                                     Func<Repo, Commit?> getTargetTip,
                                     out IReadOnlyList<(Repo Repo, MergeSource Source)> upstreams )
        {
            var result = new List<(Repo, MergeSource)>();
            upstreams = result;
            var allRepos = plugin.World.GetAllDefinedRepo( monitor );
            var context = plugin._branchModel.Get( monitor, repo ).Root.GitBranch;
            if( allRepos == null || context == null ) return false;
            var solution = plugin._shallowSolution.GetShallowSolution( monitor, repo, source.Branch ?? context, source.Commit, useWorkingFolder: false );
            if( solution == null ) return false;
            foreach( var u in allRepos )
            {
                if( u == repo ) continue;
                var info = plugin._versionTag.GetWithoutIssue( monitor, u, "merging a fix" );
                if( info == null ) return false;
                TagCommit? found = null;
                foreach( var c in solution.Consumed )
                {
                    if( info.TryGetTagCommit( c.Version, out var tc )
                        && tc.BuildContentInfo is { } content
                        && content.Produced.Contains( c.PackageId, StringComparer.OrdinalIgnoreCase )
                        && (found == null || found.Version < tc.Version) )
                    {
                        found = tc;
                    }
                }
                if( found == null ) continue;
                var tip = getTargetTip( u );
                if( tip == null ) return false;
                if( !VersionTagInfo.IsAncestorOrSelf( u.GitRepository.Repository, found.Commit, tip ) )
                {
                    result.Add( (u, CreateSource( found )) );
                }
            }
            return true;
        }
    }
}
