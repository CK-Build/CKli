using CK.Core;
using CKli.Core;
using CKli.ShallowSolution.Plugin;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CKli.BranchModel.Plugin;

public sealed partial class BranchModelPlugin
{
    /// <summary>
    /// Implements "ckli branch close" (the command is handled by the HotZone plugin, that provides the
    /// <paramref name="versionResolver"/>): closes a Conformant SVersion branch in the repositories of the current
    /// directory. It is integrated in the "dev/" branch of its closest existing parent (see <see cref="HotBranch.Close"/>).
    /// The upstreams whose versions of the branch are consumed by a closed repository are also closed. The branch leaves
    /// the branch model when no repository of the World has it anymore.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="context">The minimal context.</param>
    /// <param name="branchName">The branch name to close.</param>
    /// <param name="versionResolver">
    /// Optional provider of the resolver of the package versions that conflict. It receives the branch that receives the
    /// merge: the closest existing parent.
    /// </param>
    /// <param name="dryRun">
    /// True to only display what the close would do (see <see cref="HotBranch.PredictClose"/>): nothing is merged nor
    /// deleted and the branch model is not changed. This returns what the close would return: false when a merge would
    /// be left in progress or when it would fail.
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool CloseBranch( IActivityMonitor monitor,
                             CKliEnv context,
                             string branchName,
                             Func<IActivityMonitor, BranchName, IPackageVersionResolver?>? versionResolver,
                             bool dryRun = false )
    {
        if( !FindForRemoval( monitor, branchName, "close", out var b ) ) return false;
        if( b == null ) return true;
        if( b.IsRoot )
        {
            monitor.Error( "The root branch cannot be closed." );
            return false;
        }
        var scope = World.GetAllDefinedRepo( monitor, context.CurrentDirectory, allowEmpty: false );
        var all = World.GetAllDefinedRepo( monitor );
        if( scope == null || all == null ) return false;

        var infos = GetInfos( monitor, all );
        if( infos == null ) return false;
        var toClose = CollectBranchesToClose( monitor, all, infos, scope, b, out bool success );
        if( !success ) return false;
        foreach( var hb in toClose )
        {
            // Only the closed branch and the branch that receives it matter: any other branch (and its issues)
            // is irrelevant here.
            success &= hb.CheckNoIssue( monitor, $"closing '{b.Name}'" );
        }
        if( !success ) return false;
        WarnSharedWork( monitor, b, toClose );
        var report = new BranchMergeReport( dryRun, prepareMerges: versionResolver != null );
        foreach( var hb in toClose )
        {
            // A merge left in progress (or any failure) in a repository doesn't stop the others: the branch is still
            // opened there, and closing it again once the merge is committed completes it.
            var parent = hb.BranchModelInfo.GetClosestExistingBranch( b.Parent! )!.BranchName;
            Func<IActivityMonitor, IPackageVersionResolver?>? resolver = versionResolver != null
                                                                            ? m => versionResolver( m, parent )
                                                                            : null;
            success &= hb.CloseOrPredict( monitor, resolver, report );
        }
        report.Display( context.Screen, closedBranch: b.Name );
        if( dryRun || !success ) return success;
        int stillOpened = infos.Count( i => i.Branches[b.Index].Exists );
        if( stillOpened > 0 )
        {
            monitor.Info( ScreenType.ScreenTag,
                          $"Branch '{b.Name}' closed in {Repositories( toClose.Count )}, still opened in {Repositories( stillOpened )}." );
            return true;
        }
        return RemoveClosedBranch( monitor, b );
    }

    // "ckli branch merge" can have merged another opened branch in the closed one (or the closed one in the other): closing
    // integrates this work in the parent while the other branch is still opened. Git doesn't tell which branch the shared commits
    // come from: the ones that the parent doesn't have are reported. The parents of the closed branch and its children
    // are ignored, they share its work by design.
    void WarnSharedWork( IActivityMonitor monitor, BranchName b, List<HotBranch> toClose )
    {
        var others = _namespace.Branches.Where( o => o != b && !o.HasChild( b ) && !b.HasChild( o ) ).ToList();
        foreach( var o in others )
        {
            var shared = toClose.Where( hb => HasSharedWork( hb, o ) ).Select( hb => hb.Repo.DisplayPath.Path ).ToList();
            if( shared.Count > 0 )
            {
                monitor.Warn( $"""
                    Branch '{b.Name}' shares work with the opened branch '{o.Name}' that its parent doesn't have: closing '{b.Name}' also integrates this work.
                    In '{shared.Concatenate( "', '" )}'.
                    """ );
            }
        }

        static bool HasSharedWork( HotBranch hb, BranchName o )
        {
            var other = hb.BranchModelInfo.Branches[o.Index];
            var parent = hb.BranchModelInfo.GetClosestExistingBranch( hb.BranchName.Parent! );
            if( !other.Exists || parent == null ) return false;
            var git = hb.Repo.GitRepository.Repository;
            var tip = (hb.GitDevBranch ?? hb.GitBranch!).Tip;
            var otherTip = (other.GitDevBranch ?? other.GitBranch).Tip;
            var parentTip = (parent.GitDevBranch ?? parent.GitBranch!).Tip;
            var own = git.Commits.QueryBy( new CommitFilter { IncludeReachableFrom = tip, ExcludeReachableFrom = parentTip } ).Count();
            return own > 0
                   && own != git.Commits.QueryBy( new CommitFilter { IncludeReachableFrom = tip, ExcludeReachableFrom = new[] { parentTip, otherTip } } ).Count();
        }
    }

    // The branch leaves the branch model, and the profiles of the World References that it recorded ("ckli deps update")
    // leave the World definition file: both are saved and committed when the Stack is closed.
    /// <summary>
    /// Removes a branch from the branch model of the World without integrating it anywhere. The Git branches of the
    /// repositories are left as-is.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="context">The minimal context.</param>
    /// <param name="branchName">The branch name to discard.</param>
    /// <param name="dryRun">True to only display what the discard would do.</param>
    /// <returns>True on success, false on error.</returns>
    [Description( """
        [World] Removes a branch from the branch model of the World without integrating it anywhere: the Git branches of
        the repositories are left as-is.
        """ )]
    [CommandPath( "branch discard" )]
    public bool DiscardBranch( IActivityMonitor monitor,
                               CKliEnv context,
                               [Description( "Branch name to discard." )]
                               string branchName,
                               [Description( "Displays what the discard would do without changing anything." )]
                               [OptionName( "--dry-run,-d" )]
                               bool dryRun = false )
    {
        if( !FindForRemoval( monitor, branchName, "discard", out var b ) ) return false;
        if( b == null ) return true;
        if( b.IsRoot )
        {
            monitor.Error( "The root branch cannot be discarded." );
            return false;
        }
        if( dryRun )
        {
            context.Screen.Display( context.Screen.ScreenType.Text( $"Dry run: '{b.Name}' would be removed from the branch model. Nothing has been changed." ) );
            return true;
        }
        return RemoveClosedBranch( monitor, b );
    }

    // Removing a branch is idempotent: a valid branch name that is not in the branch model is a success with nothing
    // to do (the out branch is null). An invalid branch name is an error.
    bool FindForRemoval( IActivityMonitor monitor, string branchName, string action, out BranchName? b )
    {
        b = _namespace.Find( branchName );
        if( b != null ) return true;
        if( !BranchName.TryParseBranchName( monitor, branchName, out _ ) ) return false;
        monitor.Info( ScreenType.ScreenTag, $"""
            Branch '{branchName}' is not in the branch model: nothing to {action}.
            Opened branches are '{_namespace.Branches.Select( b => b.Name ).Concatenate( "', '" )}'.
            """ );
        return true;
    }

    bool RemoveClosedBranch( IActivityMonitor monitor, BranchName b )
    {
        World.DefinitionFile.RemoveReferenceProfiles( monitor, b.VersionBranchName );
        return SaveBranchNamespace( monitor, _namespace.Remove( b ) );
    }

    /// <summary>
    /// Collects the branches to close: the existing ones in the <paramref name="scope"/> and, transitively, the existing
    /// ones of the upstreams that produce a version of the branch consumed by a branch to close. Closing a downstream
    /// without them would integrate a reference to a version of the branch in the parent, and nothing would ever heal
    /// it since the upstream's parent never receives the changes that this version carries.
    /// </summary>
    List<HotBranch> CollectBranchesToClose( IActivityMonitor monitor,
                                            IReadOnlyList<Repo> all,
                                            BranchModelInfo[] infos,
                                            IReadOnlyList<Repo> scope,
                                            BranchName b,
                                            out bool success )
    {
        var upstreams = new BranchUpstreams( monitor, _shallowSolution, infos, [b] );
        var concerned = scope.Where( r => infos[r.Index].Branches[b.Index].Exists ).Select( r => r.Index ).ToList();
        if( concerned.Count == 0 )
        {
            monitor.Info( ScreenType.ScreenTag, $"Branch '{b.Name}' doesn't exist in the {Repositories( scope.Count )} here." );
        }
        var toClose = CollectWithUpstreams( all.Count,
                                            concerned,
                                            upstreams.GetUpstreams,
                                            ( u, i ) => monitor.Info( ScreenType.ScreenTag,
                                                                      $"Also closing '{b.Name}' in '{all[u].DisplayPath}': its '{b.Name}' versions are consumed by '{all[i].DisplayPath}'." ) );
        success = upstreams.Success;
        return toClose.Select( i => infos[i].Branches[b.Index] ).ToList();
    }
}
