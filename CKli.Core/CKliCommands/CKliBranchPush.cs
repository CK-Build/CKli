using CK.Core;
using CKli.Core;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

sealed class CKliBranchPush : Command
{
    public CKliBranchPush()
        : base( null,
                "branch push",
                """
                [Folders] Pushes the specified branch to its remote "origin" (creating it if it doesn't exist yet).
                When applied to multiple Repo, a warning is emitted if the branch doesn't exist.
                The branch is fetched and must be successfully merged for the push to succeed.
                """,
                [("branch", "The branch name to push.")],
                [],
                [
                    (["--all"], "Consider all the Repos' of the current World (even if current path is in a Repo).")
                ] )
    {
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        string branchName = cmdLine.EatArgument();
        bool all = cmdLine.EatFlag( "--all" );
        return ValueTask.FromResult( cmdLine.Close( monitor )
                                     && PushBranch( monitor, this, context, branchName, all, scopeAlive ) );
    }

    internal static bool PushBranch( IActivityMonitor monitor,
                                     Command command,
                                     CKliEnv context,
                                     string branchName,
                                     bool all,
                                     CancellationToken scopeAlive )
    {
        if( GitRepository.IsLocalOnlyRefName( branchName ) )
        {
            // GitRepository.PushBranch rejects it anyway: doing it here avoids opening the World for nothing.
            monitor.Error( $"Branch '{branchName}' cannot be pushed: 'local/' and 'building/' references are purely local, they must never appear on a remote." );
            return false;
        }
        if( !StackRepository.OpenWorldFromPath( monitor,
                                                context,
                                                out var stack,
                                                out var world,
                                                skipPullStack: true ) )
        {
            return false;
        }
        var s = context.Screen.ScreenType;
        try
        {
            world.SetExecutingCommand( command, scopeAlive );
            var repos = all
                        ? world.GetAllDefinedRepo( monitor )
                        : world.GetAllDefinedRepo( monitor, context.CurrentDirectory );
            if( repos == null ) return false;

            foreach( var repo in repos )
            {
                if( !repo.GitRepository.FetchRemoteBranch( monitor, branchName, withTags: false, out var branch, scopeAlive ) )
                {
                    return false;
                }
                if( branch == null )
                {
                    monitor.Warn( $"Branch '{branchName}' not found in '{repo.DisplayPath}'. Push skipped." );
                }
                else
                {
                    if( branch.IsTracking )
                    {
                        if( !repo.GitRepository.MergeTrackedBranch( monitor, ref branch ) )
                        {
                            return false;
                        }
                    }
                    if( !repo.GitRepository.PushBranch( monitor, branch, autoCreateRemoteBranch: true ) )
                    {
                        return false;
                    }
                }
            }
            return true;
        }
        finally
        {
            stack.Dispose();
        }
    }
}
