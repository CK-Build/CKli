using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

sealed class CKliPush : Command
{
    public CKliPush()
        : base( null,
                "push",
                """
                [Folders] Pushes the Stack repository and all Repo's local branches that track a remote branch.
                A pull is done before: it must be successful for the actual push to be done.
                A merge of this pull that conflicts is left in progress on the branch named by --branch (see 'ckli pull').
                A local branch that a plugin requires (like a Branch Model one) is pushed even if it tracks no remote branch yet.
                """,
                [],
                [
                    (["--branch", "-b"], "The branch you work on: a merge that conflicts there is left in progress (its \"dev/\" branch when it exists).", false),
                ],
                [
                    (["--stack-only"], "Only push the Stack repository, not the Repos."),
                    (["--all"], "Consider all the Repos' of the current World (even if current path is in a Repo)."),
                    (["--continue-on-error"], "Continues even on error. By default the first error stops the operation."),
                    (["--max-dop"], "Limits the parallelism when pulling and pushing the repositories."),
                    ([JsonScreen.FlagName], JsonScreen.FlagDescription)
                ],
                summary: "[Folders] Pushes the Stack repository and all Repo's local branches that track a remote branch." )
    {
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        string? branch = cmdLine.EatSingleOption( "--branch", "-b" );
        bool stackOnly = cmdLine.EatFlag( "--stack-only" );
        bool all = cmdLine.EatFlag( "--all" );
        bool continueOnError = cmdLine.EatFlag( "--continue-on-error" );
        bool json = cmdLine.EatFlag( JsonScreen.FlagName );
        if( !PluginBase.ParseInteger( monitor,
                                      "--max-dop",
                                      cmdLine.EatSingleOption( "--max-dop" ),
                                      out int maxDop,
                                      defaultValue: 0,
                                      minValue: 1 )
            || !cmdLine.Close( monitor )
            || !context.CheckJsonFlag( monitor, json, out _ ) )
        {
            return ValueTask.FromResult( false );
        }
        return new ValueTask<bool>( PushAsync( monitor, this, context, stackOnly, all, continueOnError, maxDop, branch, scopeAlive ) );
    }

    static async Task<bool> PushAsync( IActivityMonitor monitor,
                                       Command command,
                                       CKliEnv context,
                                       bool stackOnly,
                                       bool all,
                                       bool continueOnError,
                                       int maxDop,
                                       string? branch,
                                       CancellationToken scopeAlive )
    {
        if( !StackRepository.OpenWorldFromPath( monitor,
                                                context,
                                                out var stack,
                                                out var world,
                                                skipPullStack: false ) )
        {
            return false;
        }
        try
        {
            world.SetExecutingCommand( command, scopeAlive );
            // The Stack has been opened with pull. If this succeeded, we push
            // it immediately.
            bool success = stack.PushChanges( monitor );
            if( !stackOnly && (success || continueOnError) )
            {
                // If we must handle the Repos, we first pull them.
                var repos = all
                     ? world.GetAllDefinedRepo( monitor )
                     : world.GetAllDefinedRepo( monitor, context.CurrentDirectory );
                success = repos != null
                          && await PullAndPushAsync( monitor, context, world, repos, maxDop, continueOnError, branch, setJsonData: true, scopeAlive )
                                    .ConfigureAwait( false )
                          && success;
            }
            return stack.Close( monitor ) && success;
        }
        finally
        {
            // On error, don't save a dirty World's DefinitionFile.
            stack.Dispose();
        }
    }

    /// <summary>
    /// Pulls the repositories, then pushes their branches that track an "origin" branch (and the ones that the
    /// <see cref="WorldEvents.Pushing"/> handlers name). Used by "ckli push" and "ckli repo remove".
    /// </summary>
    /// <returns>True on success, false on error. When the pull fails, nothing is pushed.</returns>
    internal static async Task<bool> PullAndPushAsync( IActivityMonitor monitor,
                                                       CKliEnv context,
                                                       World world,
                                                       IReadOnlyList<Repo> repos,
                                                       int maxDop,
                                                       bool continueOnError,
                                                       string? branch,
                                                       bool setJsonData,
                                                       CancellationToken scopeAlive )
    {
        // Even if we "continue on error", if pull fails, we don't push.
        // Instead of working branch per branch, we pull (fetch-merge) all branches
        // first and then push them (CKliPull.DoPullAsync fetches all remote branches and then
        // merges them).
        // The pull associates the untracked branches to their existing "origin" branch: the ones that
        // remain untracked have no remote branch yet. The Pushing event names the ones that must be
        // pushed anyway.
        (bool Success, IReadOnlySet<string>? Names) trackedBranchNames = default;
        if( !await CKliPull.DoPullAsync( monitor, world, context.Screen, repos, withTags: false, maxDop, continueOnError, branch, dryRun: false, setJsonData, scopeAlive )
                           .ConfigureAwait( false )
            || !(trackedBranchNames = await RaisePushingAsync( monitor, context, world, repos ).ConfigureAwait( false )).Success )
        {
            return false;
        }
        bool success;
        // Repositories are independent: they are pushed in parallel, exactly like they have
        // just been pulled. Each of them is pushed by a single network operation (see PushOne).
        using( monitor.OpenInfo( $"Pushing {repos.Count} repositories ({(maxDop <= 0 ? "parallel" : $"--max-dop {maxDop}")})." ) )
        {
            var pool = new ActivityMonitorAsyncPool( maxDop <= 0 ? int.MaxValue : maxDop );
            // SoftStop: on error, the started repositories end but no new one is pushed.
            success = await pool.ParallelAsync( repos,
                                                ( monitor, repo, cancellation ) => PushOne( monitor, repo, trackedBranchNames.Names ),
                                                continueOnError ? ParallelErrorBehavior.Ignore : ParallelErrorBehavior.SoftStop,
                                                scopeAlive )
                                .ConfigureAwait( false );
        }
        // The status after the push replaces the one after the pull.
        if( setJsonData && context.Screen is JsonScreen json )
        {
            json.SetData( "repos", Repo.ToJson( repos, refreshStatus: true ) );
        }
        return success;
    }

    static async Task<(bool Success, IReadOnlySet<string>? Names)> RaisePushingAsync( IActivityMonitor monitor,
                                                                                      CKliEnv context,
                                                                                      World world,
                                                                                      IReadOnlyList<Repo> repos )
    {
        if( !world.Events._pushingEventSender.HasHandlers ) return (true, null);
        var e = new PushingEventArgs( monitor, context, world, repos );
        bool success = await world.Events._pushingEventSender.SafeRaiseAsync( monitor, e ).ConfigureAwait( false )
                       && e.Success;
        return (success, e.TrackedBranchNames);
    }

    /// <summary>
    /// Pushes all the branches of one repository that track an "origin" branch with a single call to
    /// <see cref="GitRepository.Push"/>: a push is a full connection to the remote and the low level push
    /// handles any number of ref specs at once (and the pending <see cref="GitRepository.DeferredPushRefSpecs"/>).
    /// <para>
    /// This must never be called concurrently for the same <paramref name="repo"/>: a <see cref="GitRepository"/>
    /// is not thread safe. Parallelism here is across repositories only.
    /// </para>
    /// <para>
    /// A local branch named by <paramref name="trackedBranchNames"/> (see <see cref="PushingEventArgs.EnsureTracking"/>)
    /// that tracks no branch is first configured to track its "origin" branch.
    /// </para>
    /// </summary>
    static bool PushOne( IActivityMonitor monitor, Repo repo, IReadOnlySet<string>? trackedBranchNames )
    {
        var git = repo.GitRepository;
        var refSpecs = new List<string>();
        // Branches.Update changes the collection: works on a snapshot.
        foreach( var branch in git.Repository.Branches.ToList() )
        {
            var b = branch;
            if( b.IsRemote ) continue;
            var tracked = b.TrackedBranch;
            if( tracked == null
                && trackedBranchNames != null
                && trackedBranchNames.Contains( b.FriendlyName )
                && !GitRepository.IsLocalOnlyRefName( b.FriendlyName ) )
            {
                monitor.Info( $"Branch '{b.FriendlyName}' of '{repo.DisplayPath}' has no tracked branch: it now tracks 'origin/{b.FriendlyName}'." );
                b = git.Repository.Branches.Update( b, u => { u.Remote = "origin"; u.UpstreamBranch = b.CanonicalName; } );
                tracked = b.TrackedBranch;
            }
            if( tracked == null
                || !tracked.CanonicalName.StartsWith( "refs/remotes/origin/", StringComparison.Ordinal ) )
            {
                continue;
            }
            if( GitRepository.IsLocalOnlyRefName( b.FriendlyName ) )
            {
                // Not an error here: this pushes whatever tracks a remote branch, the user doesn't name them.
                // GitRepository.Push skips such a ref spec anyway: warning here names the branch.
                monitor.Warn( $"Skipping branch '{b.FriendlyName}' of '{repo.DisplayPath}': 'local/' and 'building/' references are never pushed." );
                continue;
            }
            refSpecs.Add( $"{b.CanonicalName}:{b.CanonicalName}" );
        }
        if( refSpecs.Count == 0 && git.DeferredPushRefSpecs.Count == 0 && git.PersistentDeferredPushRefSpecs.Count == 0 )
        {
            monitor.Trace( $"No branch tracking 'origin' to push in '{repo.DisplayPath}'." );
            return true;
        }
        using( monitor.OpenInfo( $"Pushing branches of '{repo.DisplayPath}'." ) )
        {
            return git.GetRemote( monitor, "origin", forWrite: true, out var remote, out var creds )
                   && git.Push( monitor, remote, creds, refSpecs );
        }
    }
}
