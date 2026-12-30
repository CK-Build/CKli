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
    /// Implements "ckli branch merge" (the command is handled by the HotZone plugin): merges once a branch into another one
    /// that is not its child, in the repositories of the current directory where the source exists. Nothing is recorded in
    /// the branch model and the source stays opened.
    /// <para>
    /// The upstreams whose versions of the source are consumed are also merged (like <see cref="CloseBranch"/> does), and the
    /// references to the World's packages are aligned on the target (see <see cref="HotBranch.MergeFrom"/>): the target
    /// never references a version of the source, its next build produces its own versions.
    /// </para>
    /// <para>
    /// All the checks are done before the first merge. A merge that conflicts (it is left in progress) doesn't stop the other
    /// repositories: running the command again once it is committed completes it.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="context">The minimal context.</param>
    /// <param name="source">The name of the source: a branch of the branch model unless <paramref name="provider"/> is not null.</param>
    /// <param name="into">The target branch. By default, the currently checked out branch.</param>
    /// <param name="all">Consider all the Repos of the current World (even if current path is in a Repo).</param>
    /// <param name="provider">Provides the source when it is not a branch of the branch model.</param>
    /// <param name="versionResolver">Provider of the resolver of the package versions of a branch.</param>
    /// <param name="onMerging">
    /// Optional callback for each repository where the target doesn't contain the source (dry run included). It receives the
    /// target branch, its current tip and the merged commit.
    /// </param>
    /// <param name="dryRun">True to only display what the merge would do.</param>
    /// <returns>True on success, false on error.</returns>
    public bool MergeBranch( IActivityMonitor monitor,
                             CKliEnv context,
                             string source,
                             string? into,
                             bool all,
                             IMergeSourceProvider? provider,
                             Func<IActivityMonitor, BranchName, IPackageVersionResolver?> versionResolver,
                             Action<HotBranch, Commit, Commit>? onMerging = null,
                             bool dryRun = false )
    {
        var allRepos = World.GetAllDefinedRepo( monitor );
        var scope = all ? allRepos : World.GetAllDefinedRepo( monitor, context.CurrentDirectory, allowEmpty: false );
        if( allRepos == null || scope == null ) return false;

        BranchName? sourceName = null;
        if( provider == null )
        {
            sourceName = _namespace.FindRequired( monitor, _namespace.RemoveDevPrefix( source, out _ ) );
            if( sourceName == null ) return false;
            source = sourceName.Name;
        }
        // Read before the BranchModelInfo exist: obtaining one can auto fix a useless "dev/" branch, which
        // deletes it and checks out its base branch.
        var checkedOut = allRepos.Select( r => r.GitRepository.CurrentBranchName ).ToArray();
        var infos = GetInfos( monitor, allRepos );
        if( infos == null ) return false;

        if( sourceName != null )
        {
            scope = scope.Where( r => infos[r.Index].Branches[sourceName.Index] is { } b && (b.Exists || b.HasOrphanDevBranch) ).ToList();
            if( scope.Count == 0 )
            {
                monitor.Error( $"Branch '{source}' doesn't exist in the current repositories: there is nothing to merge." );
                return false;
            }
        }
        var target = FindMergeTarget( monitor, into, scope, checkedOut );
        if( target == null ) return false;
        if( sourceName != null )
        {
            if( target == sourceName )
            {
                monitor.Error( $"Branch '{source}' cannot be merged into itself. Use --into to specify the target branch." );
                return false;
            }
            if( sourceName.HasChild( target ) )
            {
                monitor.Error( $"Branch '{source}' is a parent of '{target.Name}'. Use 'ckli branch sync {target.Name}' to synchronize it." );
                return false;
            }
            provider = new BranchSourceProvider( this, infos, sourceName, target, dryRun );
        }
        Throw.DebugAssert( provider != null );

        // Collects the sources: first the scope, then the upstreams.
        bool success = true;
        var sources = new MergeSource?[infos.Length];
        foreach( var r in scope )
        {
            success &= provider.TryGetSource( monitor, r, out sources[r.Index] );
        }
        if( !success ) return false;
        var initial = scope.Where( r => sources[r.Index] != null ).Select( r => r.Index ).ToList();
        if( initial.Count == 0 )
        {
            monitor.Error( $"'{source}' doesn't exist in the current repositories: there is nothing to merge." );
            return false;
        }
        var toMerge = CollectWithUpstreams( infos.Length,
                                            initial,
                                            GetUpstreams,
                                            ( u, i ) => monitor.Info( ScreenType.ScreenTag,
                                                                      $"Also merging {sources[u]!.Name} in '{allRepos[u].DisplayPath}': its versions are consumed by '{allRepos[i].DisplayPath}'." ) );
        if( !success ) return false;

        // Checks everything before the first merge.
        var pending = new List<HotBranch>();
        foreach( var i in toMerge )
        {
            var hb = infos[i].Branches[target.Index];
            if( !hb.CheckNoIssue( monitor, $"merging into '{target.Name}'" ) )
            {
                success = false;
                continue;
            }
            var tip = hb.GetTipOrStartCommit( monitor );
            if( tip == null )
            {
                success = false;
                continue;
            }
            // A missing target branch is not created when it has nothing to receive.
            if( !hb.IsMerged( sources[i]!.Commit, tip ) )
            {
                pending.Add( hb );
                onMerging?.Invoke( hb, tip, sources[i]!.Commit );
            }
        }
        if( !success ) return false;

        // The versions of the target are the ones of its closest parent that exists in at least one repository.
        var view = target;
        while( !view.IsRoot && !infos.Any( i => i.Branches[view.Index].Exists ) ) view = view.Parent;
        Func<IActivityMonitor, IPackageVersionResolver?> resolver = m => versionResolver( m, view );
        // The resolver reads the working folders: it must be obtained before a merge is left in progress in one of them. With
        // a single repository, it is obtained only if a reference must be aligned.
        if( !dryRun && pending.Count > 1 && resolver( monitor ) == null ) return false;

        var report = new BranchMergeReport( dryRun, prepareMerges: true );
        var merged = new List<string>();
        foreach( var hb in pending )
        {
            int i = hb.Repo.Index;
            var s = sources[i]!;
            if( dryRun )
            {
                success &= report.OnPrediction( hb.PredictMergeFrom( monitor, s, resolver, out var conflict ), conflict );
                continue;
            }
            if( !hb.MergeFrom( monitor, s, resolver, report.OnPreparedMerge ) )
            {
                success = false;
                continue;
            }
            merged.Add( hb.Repo.DisplayPath.Path );
            // When the target was checked out, its work goes on in its "dev/" branch (the merge may have just created it).
            if( checkedOut[i] == target.Name || checkedOut[i] == target.DevName )
            {
                success &= hb.Repo.GitRepository.Checkout( monitor, (hb.GitDevBranch ?? hb.GitBranch)! );
            }
        }
        report.Display( context.Screen );
        if( pending.Count == 0 )
        {
            monitor.Info( ScreenType.ScreenTag, $"'{target.Name}' already contains '{source}': nothing to merge." );
        }
        else if( merged.Count > 0 )
        {
            monitor.Info( ScreenType.ScreenTag, $"Merged '{source}' into '{target.DevName}' in {Repositories( merged.Count )}: '{merged.Concatenate( "', '" )}'." );
        }
        return success;

        IEnumerable<int> GetUpstreams( int i )
        {
            if( !provider.TryGetUpstreams( monitor,
                                           allRepos[i],
                                           sources[i]!,
                                           r => infos[r.Index].Branches[target.Index].GetTipOrStartCommit( monitor ),
                                           out var upstreams ) )
            {
                success = false;
                return [];
            }
            foreach( var (r, s) in upstreams ) sources[r.Index] ??= s;
            return upstreams.Select( u => u.Repo.Index );
        }
    }

    BranchName? FindMergeTarget( IActivityMonitor monitor, string? into, IReadOnlyList<Repo> scope, string[] checkedOut )
    {
        if( !string.IsNullOrWhiteSpace( into ) )
        {
            return _namespace.FindRequired( monitor, _namespace.RemoveDevPrefix( into, out _ ) );
        }
        var current = scope.Select( r => _namespace.RemoveDevPrefix( checkedOut[r.Index], out _ ) ).Distinct().ToList();
        var target = current.Count == 1 ? _namespace.Find( current[0] ) : null;
        if( target == null )
        {
            monitor.Error( current.Count == 1
                            ? $"The checked out branch '{current[0]}' is not a branch of the branch model. Use --into to specify the target branch."
                            : $"The checked out branch is not the same across the repositories ('{current.Concatenate( "', '" )}'). Use --into to specify the target branch." );
        }
        return target;
    }

    /// <summary>
    /// The source is a branch of the branch model. An upstream is considered in the closest existing branch among the source
    /// and its parents that the target must not reference: a "explo/a" that is a child of "explo/x" can consume versions of
    /// "explo/x", that a "explo/b" child of "stable" cannot reference.
    /// </summary>
    sealed class BranchSourceProvider : IMergeSourceProvider
    {
        readonly BranchModelPlugin _plugin;
        readonly BranchModelInfo[] _infos;
        readonly BranchName _source;
        readonly List<BranchName> _hidden;
        readonly bool _dryRun;
        BranchUpstreams? _upstreams;

        public BranchSourceProvider( BranchModelPlugin plugin, BranchModelInfo[] infos, BranchName source, BranchName target, bool dryRun )
        {
            _plugin = plugin;
            _infos = infos;
            _source = source;
            _dryRun = dryRun;
            _hidden = new List<BranchName>();
            for( var b = source; b != null && b != target && !b.HasChild( target ); b = b.Parent ) _hidden.Add( b );
        }

        public bool TryGetSource( IActivityMonitor monitor, Repo repo, out MergeSource? source ) => TryGetSource( monitor, _infos[repo.Index].Branches[_source.Index], out source );

        bool TryGetSource( IActivityMonitor monitor, HotBranch hb, out MergeSource? source )
        {
            source = null;
            if( hb.HasIssue() )
            {
                monitor.Error( $"Please fix the '{hb.BranchName.Name}' branch issue in '{hb.Repo.DisplayPath}' before merging it." );
                return false;
            }
            if( !hb.Exists ) return true;
            // Like the parent of a synchronized branch, the source is up-to-date with its remote branches.
            if( !_dryRun && !hb.Synchronize( monitor, BranchLinkType.Manual ) ) return false;
            var b = hb.GitDevBranch ?? hb.GitBranch;
            source = new MergeSource( b.Tip, $"branch '{b.FriendlyName}'", b );
            return true;
        }

        public bool TryGetUpstreams( IActivityMonitor monitor,
                                     Repo repo,
                                     MergeSource source,
                                     Func<Repo, Commit?> getTargetTip,
                                     out IReadOnlyList<(Repo Repo, MergeSource Source)> upstreams )
        {
            _upstreams ??= new BranchUpstreams( monitor, _plugin._shallowSolution, _infos, _hidden );
            var result = new List<(Repo, MergeSource)>();
            bool success = _upstreams.Success;
            foreach( var u in _upstreams.GetUpstreams( repo.Index ) )
            {
                if( TryGetSource( monitor, _upstreams.GetHead( u )!, out var s ) )
                {
                    if( s != null ) result.Add( (_infos[u].Repo, s) );
                }
                else
                {
                    success = false;
                }
            }
            upstreams = result;
            return success;
        }
    }
}
