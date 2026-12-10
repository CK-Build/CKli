using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

sealed class CKliStatus : Command
{
    public CKliStatus()
        : base( null,
                "status",
                """
                [Folders] In a stack lists the World's Repos folder, current branch name, remote commit diffs and remote origin url.
                Outside a stack, lists all the stacks that exist locally.
                """,
                [], [],
                [
                    (["--by-branch", "-b"], "Group by current branch names."),
                    (["--all"], "Lists all the Repos of the current World (even if current path is in a Repo)."),
                    (["--skip-pull-stack"], "Don't update the stack repository."),
                    ([JsonScreen.FlagName], JsonScreen.FlagDescription)
               ],
                summary: "[Folders] Lists the World's Repos, or every Stack that exists locally when outside a Stack." )
    {
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        bool byBranch = cmdLine.EatFlag( "--by-branch", "-b" );
        bool all = cmdLine.EatFlag( "--all" );
        bool skipPullStack = cmdLine.EatFlag( "--skip-pull-stack" );
        bool json = cmdLine.EatFlag( JsonScreen.FlagName );
        return ValueTask.FromResult( cmdLine.Close( monitor )
                                     && context.CheckJsonFlag( monitor, json, out var jsonScreen )
                                     && DisplayRepos( monitor, this, context, jsonScreen, skipPullStack, byBranch, all, scopeAlive ) );
    }

    static bool DisplayRepos( IActivityMonitor monitor,
                              Command command,
                              CKliEnv context,
                              JsonScreen? jsonScreen,
                              bool skipPullStack,
                              bool byBranch,
                              bool all,
                              CancellationToken scopeAlive )
    {
        var (stack, world) = StackRepository.TryOpenWorldFromPath( monitor, context, out var error, skipPullStack );
        if( error )
        {
            return false;
        }
        try
        {
            var screen = context.Screen.ScreenType;
            IRenderable display;
            if( stack == null )
            {
                if( jsonScreen != null )
                {
                    jsonScreen.SetData( "stacks", GetStackRegistryJson( monitor ) );
                    return true;
                }
                display = RenderStackRegistry( monitor, screen );
            }
            else
            {
                Throw.DebugAssert( world != null );
                world.SetExecutingCommand( command, scopeAlive );
                var repos = all
                        ? world.GetAllDefinedRepo( monitor )
                        : world.GetAllDefinedRepo( monitor, context.CurrentDirectory, allowEmpty: false );
                if( repos == null ) return false;

                // "--by-branch" is a display option: the JSON repositories carry their branch.
                if( jsonScreen != null )
                {
                    jsonScreen.SetData( "stack", new JsonObject
                    {
                        ["name"] = stack.StackName,
                        ["isPublic"] = stack.IsPublic,
                        ["workingFolder"] = stack.StackWorkingFolder.Path,
                        ["originUrl"] = stack.OriginUrl.ToString()
                    } );
                    jsonScreen.SetData( "world", world.Name.FullName );
                    jsonScreen.SetData( "worldRepoCount", world.Layout.Count );
                    jsonScreen.SetData( "repos", Repo.ToJson( repos ) );
                    return true;
                }

                all = repos.Count == world.Layout.Count;
                var repoCount = all
                                ? $"({world.Layout.Count} repositories)"
                                : $"({repos.Count} out of {world.Layout.Count} repositories)";

                display = new Collapsable( screen.Text( $"{(stack.IsPublic ? "Public" : "Private")} stack", foreColor: ConsoleColor.Gray )
                                                     .AddRight( screen.Text( stack.StackName )
                                                                      .Box( marginLeft: 1, foreColor: ConsoleColor.White, marginRight: 1 )
                                                                      .AddRight( screen.Text( repoCount ) ) )
                                            .AddBelow( screen.Text( stack.StackWorkingFolder )
                                                             .HyperLink( new Uri( stack.StackWorkingFolder ) )
                                                              .Box( marginLeft: 1, foreColor: ConsoleColor.DarkGreen ),
                                                       screen.Text( stack.OriginUrl.ToString() )
                                                             .HyperLink( stack.OriginUrl )
                                                             .Box( marginLeft: 1, foreColor: ConsoleColor.DarkBlue ) ) );

                if( byBranch )
                {
                    display = display.AddBelow(
                        repos.GroupBy( r => r.GitStatus.CurrentBranchName )
                             .OrderBy( g => g.Key )
                             .Select( g => new Collapsable(
                                 screen.Text( g.Key )
                                 .AddBelow( screen.Unit.AddBelow( g.OrderBy( r => r.Index )
                                                                   .Select( r => r.ToRenderable( screen, false, true, true ) ) )
                                                           .TableLayout() ) )
                             ) );
                }
                else
                {
                    var list = screen.Unit.AddBelow( repos.Select( r => r.ToRenderable( screen, true, true, true ) ) )
                                          .TableLayout();
                    display = display.AddBelow( list );
                }
            }
            context.Screen.Display( display );
            return true;
        }
        finally
        {
            stack?.Dispose();
        }
    }

    // [ { "url": "...", "isPrivate": false, "paths": [ { "path": "C:/Dev/CK", "isDuplicate": false } ] } ]
    // "isPrivate" is null when the Stack is registered both as public and private.
    static JsonArray GetStackRegistryJson( IActivityMonitor monitor )
    {
        var result = new JsonArray();
        foreach( var g in ReadStackRegistry( monitor ) )
        {
            result.Add( new JsonObject
            {
                ["url"] = g.Url.ToString(),
                ["isPrivate"] = g.IsPrivate,
                ["paths"] = new JsonArray( g.Paths.Select( p => (JsonNode)new JsonObject
                {
                    ["path"] = p.Path.Path,
                    ["isDuplicate"] = p.IsDuplicate
                } ).ToArray() )
            } );
        }
        return result;
    }

    static IRenderable RenderStackRegistry( IActivityMonitor monitor, ScreenType screenType )
    {
        IRenderable display = screenType.Unit;
        foreach( var g in ReadStackRegistry( monitor ) )
        {
            display = display.AddBelow( new Collapsable( screenType.Text( g.Url.ToString(), foreColor: ConsoleColor.DarkBlue ).HyperLink( g.Url )
                                                                   .AddRight( screenType.Text( g.IsPrivate switch
                                                                                                {
                                                                                                    true => "[Private]",
                                                                                                    false => "[Public]",
                                                                                                    _ => "[⚠Public/Private]"
                                                                                                },
                                                                                                foreColor: g.IsPrivate is null
                                                                                                            ? ConsoleColor.Red
                                                                                                            : ConsoleColor.DarkGray )
                                                                                        .Box( marginLeft: 1 ) )
                                                         .AddBelow( g.Paths.Select( p => OnePath( screenType, p.Path, p.IsDuplicate ) ) ) ) );
        }
        return display;

        static IRenderable OnePath( ScreenType screen, NormalizedPath path, bool isDuplicate )
        {
            var p = screen.Text( path.RemoveLastPart() + '/', foreColor: ConsoleColor.DarkGray )
                             .AddRight( screen.Text( path.LastPart, foreColor: isDuplicate ? ConsoleColor.Gray : ConsoleColor.White ) );

            return p.HyperLink( new Uri( path ) );
        }
    }

    static IEnumerable<(Uri Url, bool? IsPrivate, IOrderedEnumerable<(Uri Url, NormalizedPath Path, bool IsDuplicate, bool IsPrivate)> Paths)> ReadStackRegistry( IActivityMonitor monitor )
    {
        return StackRepository.ReadRegistry( monitor )
                              .Select( Expand )
                              .GroupBy( s => s.Url )
                              .Select( g => (Url: g.Key, IsPrivate: UnifyBool( g.Select( p => p.IsPrivate ) ), Paths: g.OrderBy( s => s.IsDuplicate ).ThenBy( s => s.Path )) );

        static (Uri Url, NormalizedPath Path, bool IsDuplicate, bool IsPrivate) Expand( KeyValuePair<NormalizedPath, Uri> kv )
        {
            var isPrivate = kv.Key.LastPart.Equals( StackRepository.PrivateStackName, StringComparison.OrdinalIgnoreCase );
            var path = kv.Key.RemoveLastPart();
            var name = path.LastPart;
            bool isDuplicate = false;
            if( name.StartsWith( StackRepository.DuplicatePrefix, StringComparison.OrdinalIgnoreCase ) )
            {
                name = name.Substring( StackRepository.DuplicatePrefix.Length );
                isDuplicate = true;
            }
            return (kv.Value, path, isDuplicate, isPrivate);
        }

        static bool? UnifyBool( IEnumerable<bool> enumerable )
        {
            bool allTrue = enumerable.All( Util.FuncIdentity );
            bool allFalse = enumerable.All( x => !x );
            return allTrue
                    ? true
                    : allFalse
                        ? false
                        : null;
        }
    }
}
