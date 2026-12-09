using CK.Core;
using CKli.Core;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

sealed class CKliRepoRemove : Command
{
    public CKliRepoRemove()
        : base( null,
                "repo remove",
                """
                Removes a repository from the current world: its local clone is deleted.
                With --archive, its remote repository is archived afterwards (when the hosting provider cannot
                archive, this only emits a warning) and the local clone must have no unpushed work: uncommitted
                changes, stashes or commits that no remote branch contains.
                """,
                [("nameOrUrl", "Name or url of the repository to remove.")],
                [],
                [
                    (["--archive"], "Archives the remote repository once removed from the World."),
                    (["--allow-lts"], "Allows the current world to be a Long Term Support world.")
                ],
                summary: "Removes a repository from the current world." )
    {
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        string nameOrUrl = cmdLine.EatArgument();
        bool archive = cmdLine.EatFlag( "--archive" );
        bool allowLTS = cmdLine.EatFlag( "--allow-lts" );
        if( !cmdLine.Close( monitor ) )
        {
            return ValueTask.FromResult( false );
        }
        return new ValueTask<bool>( RepoRemoveAsync( monitor, this, context, nameOrUrl, archive, allowLTS, scopeAlive ) );
    }

    static async Task<bool> RepoRemoveAsync( IActivityMonitor monitor,
                                             Command command,
                                             CKliEnv context,
                                             string nameOrUrl,
                                             bool archive,
                                             bool allowLTS,
                                             CancellationToken scopeAlive )
    {
        if( !StackRepository.OpenWorldFromPath( monitor, context, out var stack, out var world, skipPullStack: true ) )
        {
            return false;
        }
        try
        {
            world.SetExecutingCommand( command, scopeAlive );
            if( !allowLTS && !world.Name.IsDefaultWorld )
            {
                return CKliRepoAdd.RequiresAllowLTS( monitor, world.Name );
            }
            if( !archive )
            {
                // RemoveRepository handles the WorldDefinition file save and commit.
                return world.RemoveRepository( monitor, nameOrUrl );
            }
            if( !world.TryFindLayout( nameOrUrl, out var layout ) )
            {
                monitor.Error( $"""
                    Repository '{nameOrUrl}' is not defined in world '{world.Name.FullName}': there is nothing to remove.
                    To archive a remote repository that is no longer in the World, use 'ckli remote archive <url>'.
                    """ );
                return false;
            }
            // Once archived, the remote is read-only: the clone's unpushed work would be lost (or require an unarchive).
            // The clone is read without loading the Repo: a loaded Repo prevents the layout from changing.
            if( Directory.Exists( layout.Path.AppendPart( ".git" ) ) )
            {
                using var git = new LibGit2Sharp.Repository( layout.Path );
                var unpushed = GitRepository.GetUnpushedWork( git );
                if( unpushed.Count > 0 )
                {
                    monitor.Error( $"""
                        Repository '{layout.Path.LastPart}' has unpushed work: {unpushed.Concatenate( "; " )}.
                        Push it (or discard it) before removing and archiving the repository.
                        """ );
                    return false;
                }
            }
            if( !world.RemoveRepository( monitor, nameOrUrl ) )
            {
                return false;
            }
            if( !await CKliRemoteArchive.SetArchivedAsync( monitor, context, layout.Url, stack.IsPublic, archive: true, scopeAlive ).ConfigureAwait( false ) )
            {
                monitor.Error( $"""
                    Repository '{layout.Path.LastPart}' has been removed from the World but its remote is not archived.
                    Run 'ckli remote archive {layout.Url}' once the problem is fixed.
                    """ );
                return false;
            }
            return true;
        }
        finally
        {
            stack.Dispose();
        }
    }

}
