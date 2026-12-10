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
                [World] Removes a repository from the current world: its local clone is deleted.
                Fails on a dirty working folder. Pushes the repository's branches first (like 'ckli push'), unless --no-push.
                The plugins check that it can leave the World first: by default, a repository whose published versions
                are still alive (they may need a fix) is refused, these versions are listed.
                With --archive, its remote repository is archived afterwards (when the hosting provider cannot
                archive, this only emits a warning) and the local clone must have no unpushed work: uncommitted
                changes, stashes or commits that no remote branch contains.
                """,
                [("nameOrUrl", "Name or url of the repository to remove.")],
                [],
                [
                    (["--no-push"], "Doesn't push the repository's branches: their unpushed commits are lost."),
                    (["--archive"], "Archives the remote repository once removed from the World."),
                    (["--allow-alive-versions"], "Removes the repository even when some of its published versions are still alive (only warns)."),
                    (["--allow-lts"], "Allows the current world to be a Long Term Support world.")
                ],
                summary: "[World] Removes a repository from the current world." )
    {
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        string nameOrUrl = cmdLine.EatArgument();
        bool noPush = cmdLine.EatFlag( "--no-push" );
        bool archive = cmdLine.EatFlag( "--archive" );
        bool allowAliveVersions = cmdLine.EatFlag( "--allow-alive-versions" );
        bool allowLTS = cmdLine.EatFlag( "--allow-lts" );
        if( !cmdLine.Close( monitor ) )
        {
            return ValueTask.FromResult( false );
        }
        return new ValueTask<bool>( RepoRemoveAsync( monitor, this, context, nameOrUrl, noPush, archive, allowAliveVersions, allowLTS, scopeAlive ) );
    }

    static async Task<bool> RepoRemoveAsync( IActivityMonitor monitor,
                                             Command command,
                                             CKliEnv context,
                                             string nameOrUrl,
                                             bool noPush,
                                             bool archive,
                                             bool allowAliveVersions,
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
            if( !world.TryFindLayout( nameOrUrl, out var layout ) )
            {
                if( !archive )
                {
                    // RemoveRepository warns that there is nothing to remove.
                    return world.RemoveRepository( monitor, nameOrUrl );
                }
                monitor.Error( $"""
                    Repository '{nameOrUrl}' is not defined in world '{world.Name.FullName}': there is nothing to remove.
                    To archive a remote repository that is no longer in the World, use 'ckli remote archive <url>'.
                    """ );
                return false;
            }
            var name = layout.Path.LastPart;
            bool isCloned = Directory.Exists( layout.Path.AppendPart( ".git" ) );
            bool mustCheck = world.Events._repoRemovingEventSender.HasHandlers;

            // The Repo is loaded when it is cloned (its working folder is checked and pushed) or when the plugins
            // must check it: a missing clone is then cloned back by GetDefinedRepo (what is published is only known
            // from the version tags).
            Repo? repo = null;
            if( isCloned || (mustCheck && !allowAliveVersions) )
            {
                repo = world.GetDefinedRepo( monitor, layout.Url.ToString() );
                if( repo == null )
                {
                    monitor.Error( isCloned
                                    ? $"Unable to load repository '{name}'."
                                    : $"""
                                      Unable to clone repository '{name}' back: its published versions can't be checked.
                                      Use --allow-alive-versions to remove it without checking them.
                                      """ );
                    return false;
                }
            }
            else if( mustCheck )
            {
                monitor.Warn( $"Repository '{name}' is not cloned: it is removed without checking its published versions (--allow-alive-versions)." );
            }

            if( repo != null )
            {
                // A dirty working folder is refused: its uncommitted changes would be lost (whatever --no-push is).
                if( isCloned && repo.GitRepository.GetSimpleStatusInfo().IsDirty )
                {
                    monitor.Error( $"""
                        Repository '{name}' has uncommitted changes (or its status can't be read): they would be lost.
                        Commit (or discard) them before removing the repository.
                        """ );
                    return false;
                }
                if( mustCheck )
                {
                    var e = new RepoRemovingEventArgs( monitor, context, world, repo, allowAliveVersions );
                    if( !await world.Events._repoRemovingEventSender.SafeRaiseAsync( monitor, e ).ConfigureAwait( false )
                        || !e.Success )
                    {
                        monitor.Error( $"Repository '{name}' has not been removed." );
                        return false;
                    }
                }
                // Like "ckli push" for this repository: a pull, then its branches that track a remote branch (and the
                // ones that the plugins name). A failed pull or push removes nothing.
                if( !noPush
                    && !await CKliPush.PullAndPushAsync( monitor, context, world, [repo], maxDop: 0, continueOnError: false, branch: null, setJsonData: false, scopeAlive )
                                      .ConfigureAwait( false ) )
                {
                    monitor.Error( $"""
                        Unable to pull and push repository '{name}': it has not been removed.
                        Use --no-push to remove it without pushing (its unpushed commits are lost).
                        """ );
                    return false;
                }
            }

            // Once archived, the remote is read-only: the clone's unpushed work (stashes, branches that track no remote
            // branch, everything with --no-push) would be lost (or require an unarchive).
            if( archive && repo != null )
            {
                var unpushed = GitRepository.GetUnpushedWork( repo.GitRepository.Repository );
                if( unpushed.Count > 0 )
                {
                    monitor.Error( $"""
                        Repository '{name}' has unpushed work: {unpushed.Concatenate( "; " )}.
                        Push it (or discard it) before removing and archiving the repository.
                        """ );
                    return false;
                }
            }

            if( !world.CanChangeLayout )
            {
                // A loaded Repo prevents the layout from changing: the removal is done by a new World. It doesn't
                // need the plugins (and they must not see a World where the repository is being removed).
                stack.Dispose();
                if( !StackRepository.OpenWorldFromPath( monitor, context, out stack, out world, skipPullStack: true, withPlugins: false ) )
                {
                    return false;
                }
                world.SetExecutingCommand( command, scopeAlive );
            }

            // RemoveRepository handles the WorldDefinition file save and commit.
            if( !world.RemoveRepository( monitor, nameOrUrl ) )
            {
                return false;
            }
            if( archive
                && !await CKliRemoteArchive.SetArchivedAsync( monitor, context, layout.Url, stack.IsPublic, archive: true, scopeAlive ).ConfigureAwait( false ) )
            {
                monitor.Error( $"""
                    Repository '{name}' has been removed from the World but its remote is not archived.
                    Run 'ckli remote archive {layout.Url}' once the problem is fixed.
                    """ );
                return false;
            }
            return true;
        }
        finally
        {
            stack?.Dispose();
        }
    }
}
