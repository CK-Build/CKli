using CK.Core;
using CKli.Core;
using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

sealed class CKliTagList : Command
{
    public CKliTagList()
        : base( null,
                "tag list",
                """
                [Folders] Lists local tags and/or remote tags from the current Repo or all the Repos.
                """,
                [],
                [],
                [
                    (["--local"], "Local tags only."),
                    (["--remote"], "Remote tags only."),
                    (["--diff-only"], "Displays only differences between local and remote tags."),
                    (["--all"], "Lists for all the Repos of the current World (even if current path is in a Repo)."),
                    ([JsonScreen.FlagName], JsonScreen.FlagDescription)
                ] )
    {
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        bool all = cmdLine.EatFlag( "--all" );
        bool remote = cmdLine.EatFlag( "--remote" );
        bool local = cmdLine.EatFlag( "--local" );
        bool diffOnly = cmdLine.EatFlag( "--diff-only" );
        bool json = cmdLine.EatFlag( JsonScreen.FlagName );
        return ValueTask.FromResult( cmdLine.Close( monitor )
                                     && context.CheckJsonFlag( monitor, json, out var jsonScreen )
                                     && ListTags( monitor, this, context, jsonScreen, all, local, remote, diffOnly, scopeAlive ) );
    }

    static bool ListTags( IActivityMonitor monitor,
                          Command command,
                          CKliEnv context,
                          JsonScreen? jsonScreen,
                          bool all,
                          bool local,
                          bool remote,
                          bool diffOnly,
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
            // The JSON has one object per repository: { "repo": "X-Core", "local": {...}, "remote": {...}, "diff": {...} }
            // (see GitTagInfo.ToJson and GitTagInfo.Diff.ToJson), with the parts that the flags select.
            var jsonRepos = jsonScreen != null ? new JsonArray() : null;
            jsonScreen?.SetData( "repos", jsonRepos );
            foreach( var repo in repos )
            {
                JsonObject? jsonRepo = null;
                if( jsonRepos != null )
                {
                    jsonRepo = new JsonObject { ["repo"] = repo.DisplayPath.Path };
                    jsonRepos.Add( jsonRepo );
                }
                if( local )
                {
                    if( !repo.GitRepository.GetLocalTags( monitor, out var tags ) )
                    {
                        return false;
                    }
                    if( jsonRepo != null )
                    {
                        jsonRepo["local"] = tags.ToJson();
                    }
                    else
                    {
                        var link = s.Text( repo.DisplayPath, effect: TextEffect.Bold | TextEffect.Invert )
                                        .HyperLink( new Uri( repo.WorkingFolder ) );
                        var header = link.Box( marginRight: 1 )
                                          .AddRight( s.Text( $"{tags.Tags.Length} local tags.", effect: TextEffect.Italic ) );
                        context.Screen.Display( new Collapsable( header.AddBelow( tags.ToRenderable( s ) ) ) );
                    }
                }
                if( remote )
                {
                    if( !repo.GitRepository.GetRemoteTags( monitor, out var tags, cancellation: scopeAlive ) )
                    {
                        return false;
                    }
                    if( jsonRepo != null )
                    {
                        jsonRepo["remote"] = tags.ToJson();
                    }
                    else
                    {
                        var link = s.Text( repo.OriginUrl.ToString(), effect: TextEffect.Bold | TextEffect.Invert )
                                        .HyperLink( repo.OriginUrl );
                        var header = link.Box( marginRight: 1 ).AddRight( s.Text( $"{tags.Tags.Length} remote tags.", effect: TextEffect.Italic ) );
                        context.Screen.Display( new Collapsable( header.AddBelow( tags.ToRenderable( s ) ) ) );
                    }
                }
                if( (!local && !remote) || diffOnly )
                {
                    if( !repo.GitRepository.GetLocalTags( monitor, out var localTags ) )
                    {
                        return false;
                    }
                    if( !repo.GitRepository.GetRemoteTags( monitor, out var remoteTags, cancellation: scopeAlive ) )
                    {
                        return false;
                    }
                    var diff = new GitTagInfo.Diff( localTags, remoteTags );
                    if( jsonRepo != null )
                    {
                        jsonRepo["diff"] = diff.ToJson( withRegularTags: !diffOnly );
                        continue;
                    }
                    var link = s.Text( repo.DisplayPath, effect: TextEffect.Bold | TextEffect.Invert )
                                    .HyperLink( new Uri( repo.WorkingFolder ) );
                    context.Screen.Display( new Collapsable( link.AddBelow( diff.ToRenderable( s, withRegularTags: !diffOnly ) ) ) );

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
