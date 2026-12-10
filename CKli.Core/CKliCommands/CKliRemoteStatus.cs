using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

/// <summary>
/// "ckli remote status": displays the state of the remote repositories of the Stack and of the current World.
/// </summary>
sealed class CKliRemoteStatus : Command
{
    public CKliRemoteStatus()
        : base( null,
                "remote status",
                """
                [World] Displays the state of the remote repositories of the Stack and of the current World, as their hosting
                providers see them: whether they exist, are archived, public or private, their default branch and their
                web url. A missing remote, an archived one (it is read-only: pushing to it fails) or a remote that
                cannot be read is a warning.
                """,
                [],
                [],
                [
                    (["--max-dop"], "Limits the parallelism when querying the hosting providers.")
                ],
                summary: "[World] Displays the state of the remote repositories of the Stack and of the current World." )
    {
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        if( !PluginBase.ParseInteger( monitor,
                                      "--max-dop",
                                      cmdLine.EatSingleOption( "--max-dop" ),
                                      out int maxDop,
                                      defaultValue: 0,
                                      minValue: 1 )
            || !cmdLine.Close( monitor ) )
        {
            return ValueTask.FromResult( false );
        }
        return new ValueTask<bool>( RunAsync( monitor, this, context, maxDop, scopeAlive ) );
    }

    sealed class Entry
    {
        public Entry( string displayName, string name, Uri url, bool isStack )
        {
            DisplayName = displayName;
            Name = name;
            Url = url;
            IsStack = isStack;
        }

        public string DisplayName { get; }
        public string Name { get; }
        public Uri Url { get; }
        public bool IsStack { get; }
        public GitHostingProvider? Provider { get; set; }
        public NormalizedPath RepoPath { get; set; }
        public HostedRepositoryInfo? Info { get; set; }
    }

    static async Task<bool> RunAsync( IActivityMonitor monitor,
                                      Command command,
                                      CKliEnv context,
                                      int maxDop,
                                      CancellationToken scopeAlive )
    {
        if( !StackRepository.OpenWorldFromPath( monitor, context, out var stack, out var world, skipPullStack: true ) )
        {
            return false;
        }
        try
        {
            world.SetExecutingCommand( command, scopeAlive );
            var stackName = stack.GitRepository.RepositoryKey.RepositoryName;
            var entries = new List<Entry> { new Entry( stackName, stackName, stack.OriginUrl, isStack: true ) };
            int rootLength = world.Name.WorldRoot.Parts.Count;
            entries.AddRange( world.Layout.Select( l => new Entry( l.Path.RemoveFirstPart( rootLength ), l.Path.LastPart, l.Url, isStack: false ) ) );

            // The access keys and the providers are resolved sequentially (they come from the shared secrets store),
            // only the hosting providers are queried in parallel.
            foreach( var e in entries )
            {
                var key = GitRepositoryKey.Create( monitor, context.SecretsStore, e.Url, stack.IsPublic );
                if( key != null && key.TryGetHostingInfo( monitor, out var provider, out var repoPath ) )
                {
                    e.Provider = provider;
                    e.RepoPath = repoPath;
                }
            }
            using( monitor.OpenInfo( $"Querying {entries.Count} remote repositories ({(maxDop <= 0 ? "parallel" : $"--max-dop {maxDop}")})." ) )
            {
                var pool = new ActivityMonitorAsyncPool( maxDop <= 0 ? int.MaxValue : maxDop );
                await Task.WhenAll( entries.Where( e => e.Provider != null ).Select( e => Task.Run( async () =>
                {
                    using var m = await pool.GetAsync( scopeAlive ).ConfigureAwait( false );
                    if( m == null ) return;
                    try
                    {
                        e.Info = await e.Provider!.GetRepositoryInfoAsync( m, e.RepoPath, mustExist: false, scopeAlive ).ConfigureAwait( false );
                    }
                    catch( Exception ex )
                    {
                        m.Error( $"While reading the remote repository '{e.Url}'.", ex );
                    }
                } ) ) ).ConfigureAwait( false );
            }
            context.Screen.Display( Render( context.Screen.ScreenType, world, entries ) );
            foreach( var e in entries )
            {
                if( e.Info == null )
                {
                    monitor.Warn( $"Unable to read the remote repository of '{e.DisplayName}' ({e.Url}): see the log file." );
                }
                else if( !e.Info.Exists )
                {
                    monitor.Warn( $"The remote repository of '{e.DisplayName}' doesn't exist: {e.Url}." );
                }
                else if( e.Info.IsArchived )
                {
                    monitor.Warn( e.IsStack
                                    ? $"The Stack repository '{e.Url}' is archived: pushing to it fails. Unarchive it."
                                    : $"""
                                      The remote repository of '{e.DisplayName}' is archived: pushing to it fails.
                                      Unarchive it ('ckli remote unarchive {e.Name}') or remove it from the World ('ckli repo remove {e.Name}').
                                      """ );
                }
            }
            return true;
        }
        finally
        {
            stack.Dispose();
        }
    }

    static IRenderable Render( ScreenType screen, World world, List<Entry> entries )
    {
        var header = screen.Text( "Remote repositories of World", foreColor: ConsoleColor.Gray )
                           .AddRight( screen.Text( world.Name.FullName ).Box( marginLeft: 1, foreColor: ConsoleColor.White, marginRight: 1 ) )
                           .AddRight( screen.Text( $"({entries.Count - 1} repositories and the Stack)" ) );
        var rows = screen.Unit.AddBelow( entries.Select( e => Row( screen, e ) ) ).TableLayout();
        return header.AddBelow( rows );

        static IRenderable Row( ScreenType screen, Entry e )
        {
            var info = e.Info;
            var (state, color) = info == null
                                    ? ("unreachable", ConsoleColor.Red)
                                    : !info.Exists
                                        ? ("missing", ConsoleColor.Red)
                                        : info.IsArchived
                                            ? ("archived", ConsoleColor.Yellow)
                                            : ("ok", ConsoleColor.DarkGreen);
            var visibility = info is { Exists: true } ? (info.IsPrivate ? "private" : "public") : "-";
            var defaultBranch = info?.DefaultBranch is string b ? $"⎇ {b}" : "-";
            var webUrl = info?.WebUrl is string w && Uri.TryCreate( w, UriKind.Absolute, out var u ) ? u : e.Url;
            return screen.Text( e.DisplayName, foreColor: e.IsStack ? ConsoleColor.White : ConsoleColor.Gray ).Box( marginRight: 1 )
                         .AddRight( screen.Text( state, foreColor: color ).Box( marginRight: 1 ) )
                         .AddRight( screen.Text( visibility, foreColor: ConsoleColor.DarkGray ).Box( marginRight: 1 ) )
                         .AddRight( screen.Text( defaultBranch ).Box( marginRight: 1 ) )
                         .AddRight( screen.Text( webUrl.ToString(), foreColor: ConsoleColor.DarkBlue ).HyperLink( webUrl ) );
        }
    }
}
