using CK.Core;
using CKli.Core;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

sealed class CKliTagFetch : Command
{
    public CKliTagFetch()
        : base( null,
                "tag fetch",
                """
                [Folders] Safe "tag pull" that preserves local tags and local tags in conflicts. This creates only new local tags.
                """,
                [],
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
        bool all = cmdLine.EatFlag( "--all" );
        return ValueTask.FromResult( cmdLine.Close( monitor )
                                     && FetchTags( monitor, this, context, all, scopeAlive ) );
    }

    static bool FetchTags( IActivityMonitor monitor,
                           Command command,
                           CKliEnv context,
                           bool all,
                           CancellationToken scopeAlive )
    {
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
                if( !repo.GitRepository.FetchTags( monitor, cancellation: scopeAlive ) )
                {
                    return false;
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
