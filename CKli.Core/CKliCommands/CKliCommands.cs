using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

/// <summary>
/// Shell independent command implementations.
/// </summary>
public static class CKliCommands
{
    static readonly CommandNamespace _commands;

    static CKliCommands()
    {
        var cmds = new Dictionary<string, CommandNamespaceItem>();
        Add( cmds, new CKliClone() );
        Add( cmds, new CKliCreate() );
        Add( cmds, new CKliExec() );
        Add( cmds, new CKliFetch() );
        Add( cmds, new CKliIssue() );

        NS( cmds, "branch", "Git branch operations applied to the current Repo or to all the Repos of the World." );
        Add( cmds, new CKliBranchPush() );

        NS( cmds, "layout",
            "Reconciles the World definition file and the folders and repositories that are on the disk.",
            helpUrl: "https://github.com/CK-Build/CKli/blob/stable/README.md#core-commands" );
        Add( cmds, new CKliLayoutFix() );
        Add( cmds, new CKliLayoutXif() );

        Add( cmds, new CKliLog() );
        Add( cmds, new CKliStatus() );

        NS( cmds, "remote", "Operations on the remote repositories rather than on their local clones." );
        Add( cmds, new CKliRemoteArchive( archive: true ) );
        NS( cmds, "remote stack", "Operations on the Stack repository itself." );
        Add( cmds, new CKliRemoteStackMigrate() );
        Add( cmds, new CKliRemoteStatus() );
        Add( cmds, new CKliRemoteArchive( archive: false ) );

        NS( cmds, "repo",
            "Adds, creates and removes the Repositories of the current World.",
            helpUrl: "https://github.com/CK-Build/CKli/blob/stable/README.md#core-commands" );
        Add( cmds, new CKliRepoAdd() );
        Add( cmds, new CKliRepoCreate() );
        Add( cmds, new CKliRepoRemove() );
        //Add( cmds, new CKliRepoMove() ); => Moves to another stack.
        //Add( cmds, new CKliRepoMigrate() ); => Moves the remote git => new origin url.

        //cmds.Add( "maintenance", null );
        //cmds.Add( "maintenance hosting", null );
        //Add( cmds, new CKliMaintenanceHostingCreate() );
        //Add( cmds, new CKliMaintenanceHostingDelete() );

        NS( cmds, "plugin",
            """
            Manages the plugins of the current World: the packages or source projects it uses and
            how they are compiled into the "{WorldName}-Plugins" solution.
            """,
            summary: "Manages the plugins of the current World.",
            helpUrl: "https://github.com/CK-Build/CKli/blob/stable/README.md#plugin-commands-info-set-unset-create-add-remove-enable" );
        Add( cmds, new CKliPluginAdd() );
        Add( cmds, new CKliPluginCompile() );
        Add( cmds, new CKliPluginCreate() );
        Add( cmds, new CKliPluginDisable() );
        Add( cmds, new CKliPluginEnable() );
        Add( cmds, new CKliPluginInfo() );
        Add( cmds, new CKliPluginRemove() );
        Add( cmds, new CKliPluginSet() );
        Add( cmds, new CKliPluginUnset() );

        Add( cmds, new CKliPull() );
        Add( cmds, new CKliPush() );

        NS( cmds, "tag",
            """
            Git tag operations on the current Repo or on all the Repos of the World.
            These are raw git operations: the CKli version tags themselves ("vX.Y.Z" and their
            "local/" or "building/" prefixed forms) are handled by the VersionTag plugin.
            """,
            summary: "Git tag operations on the current Repo or on all the Repos of the World.",
            helpUrl: "https://github.com/CK-Build/CKli/blob/stable/README.md#tag-commands-list-fetch-pull-push-delete" );
        Add( cmds, new CKliTagFetch() );
        Add( cmds, new CKliTagDelete() );
        Add( cmds, new CKliTagList() );
        Add( cmds, new CKliTagPull() );
        Add( cmds, new CKliTagPush() );

        Add( cmds, new CKliUpdate() );

        NS( cmds, "world",
            """
            The definition of the current World and the locks that the developers of its Stack share.
            """,
            summary: "The definition of the current World and the locks its Stack shares.",
            helpUrl: "https://github.com/CK-Build/CKli/blob/stable/README.md#world-commands-reference-list-set-remove" );
        NS( cmds, "world lts",
            """
            Long-Term-Support Worlds of the current Stack: a LTS World maintains a previous line of
            the Stack (an older target framework for instance) beside its default World.
            """,
            summary: "Long-Term-Support Worlds of the current Stack.",
            helpUrl: "https://github.com/CK-Build/CKli/blob/stable/README.md#world-lts-commands-create-clone" );
        Add( cmds, new CKliLTSClone() );
        Add( cmds, new CKliLTSCreate() );
        NS( cmds, "world reference",
            """
            The <Reference /> elements of the current World: the other Stacks whose published
            packages this World consumes. A reference is cloned next to the World.
            """,
            summary: "The other Stacks whose published packages this World consumes.",
            helpUrl: "https://github.com/CK-Build/CKli/blob/stable/README.md#world-commands-reference-list-set-remove" );
        Add( cmds, new CKliWorldReferenceList() );
        Add( cmds, new CKliWorldReferenceRemove() );
        Add( cmds, new CKliWorldReferenceSet() );
        Add( cmds, new CKliWorldLock() );
        Add( cmds, new CKliWorldUnlock() );

        static void Add( Dictionary<string, CommandNamespaceItem> commands, Command c ) => commands.Add( c.CommandPath, c );

        // Describes an intrinsic CKli namespace. Its Origin is null: it always comes first when a
        // plugin also describes the namespace.
        static void NS( Dictionary<string, CommandNamespaceItem> commands,
                        string path,
                        string description,
                        string? summary = null,
                        string? helpUrl = null )
        {
            commands.Add( path, new CommandNamespaceItem( path,
                                                          [new CommandNamespaceItem.DescriptionPart( description,
                                                                                                     summary,
                                                                                                     null,
                                                                                                     helpUrl != null ? new Uri( helpUrl ) : null )] ) );
        }

        _commands = CommandNamespace.UnsafeCreate( cmds );

#if DEBUG
        var c = new CommandNamespaceBuilder();
        foreach( var (path,item) in cmds )
        {
            if( item is Command cmd ) c.Add( cmd );
            else c.Describe( path, item.Description, item.DescriptionParts[0].Summary, helpUrl: item.HelpUrl );
        }
        var safeBuild = c.Build( new ActivityMonitor() );
        Throw.DebugAssert( _commands.Namespace.Keys.Concatenate() == safeBuild.Namespace.Keys.Concatenate() );
        // Each NS() above must describe an actual namespace (one that at least one command populates)
        // and each namespace must be described: no CKli namespace is left with no description.
        Throw.DebugAssert( "All the intrinsic namespaces are described.",
                           safeBuild.Namespace.Values.All( i => i is Command || i.DescriptionParts.Length == 1 ) );
#endif
    }

    /// <summary>
    /// Gets the intrinsic CKli commands.
    /// </summary>
    public static CommandNamespace Commands => _commands;

    /// <summary>
    /// Helper that calls <see cref="HandleCommandAsync(IActivityMonitor, CKliEnv, CommandLineArguments)"/>.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The minimal context.</param>
    /// <param name="cmdLine">The command line to handle.</param>
    /// <returns>True on success, false on error.</returns>
    public static ValueTask<bool> ExecAsync( IActivityMonitor monitor,
                                             CKliEnv context,
                                             params IEnumerable<object> cmdLine )
    {
        return HandleCommandAsync( monitor, context, new CommandLineArguments( cmdLine.Select( o => o.ToString() ).ToArray()! ) );
    }

    /// <summary>
    /// Central command line handler.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The minimal context.</param>
    /// <param name="cmdLine">The command line to handle.</param>
    /// <returns>True on success, false on error.</returns>
    public static async ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                            CKliEnv context,
                                                            CommandLineArguments cmdLine )
    {
        using var interruptibleScope = InterruptibleScope.Create();
        if( interruptibleScope == null ) return false;

        monitor.Info( $"Executing 'ckli {cmdLine.InitialAsStringArguments}'." );
        context.OnStartCommandHandling();

        // Honor the "ckli i" if specified.
        // The command will be handled below but with the InteractiveScreen (the command may use it)
        // and we will enter the interactive loop if this is the first command (History is empty and no
        // PreviousScreen exist) rather than returning from this method (FinalHandleInteractiveAsync does this).
        var interactiveScreen = context.Screen as InteractiveScreen;
        if( interactiveScreen == null && cmdLine.HasInteractiveArgument )
        {
            interactiveScreen = context.Screen.TryCreateInteractive( monitor, context );
            if( interactiveScreen != null )
            {
                context = interactiveScreen.Context;
            }
        }

        // First, tries to locate a CKli intrinsic command and handles it independently when found:
        // one cannot mix the 2 kind of commands: some CKli commands loads the current Stack and World if
        // needed, we cannot pre-load the current World here.
        // When TryFindForExecution returns false, the command exists but it misses one or more arguments
        // and an error has been emitted: display the help.
        // If it's a CKli command (cmdLine.FoundCommand != null) and the --help has been requested,
        // also display the help.

        if( !_commands.TryFindForExecution( monitor, cmdLine, out var helpPath )
            || (cmdLine.FoundCommand != null && cmdLine.HasHelp) )
        {
            context.Screen.DisplayHelp( _commands.GetForHelp( context.Screen.ScreenType, helpPath, null ),
                                        cmdLine,
                                        (interactiveScreen != null ? null : CKliRootEnv.GlobalOptions?.Invoke()) ?? default,
                                        (interactiveScreen != null ? null : CKliRootEnv.GlobalFlags?.Invoke()) ?? default,
                                        collapsed: string.IsNullOrEmpty( helpPath ) );
            return await FinalizeCommandExecutionAsync( monitor, context, cmdLine, null, true ).ConfigureAwait( false );
        }
        // If it's a CKli command, we can now execute it.
        if( cmdLine.FoundCommand != null )
        {
            return await ExecuteCommandAsync( monitor, context, cmdLine, null, interruptibleScope.Alive ).ConfigureAwait( false );
        }
        // Not a CKli command. Opens the current World and tries to find a plugin command.
        var (stack, world) = StackRepository.TryOpenWorldFromPath( monitor, context, out bool error, skipPullStack: true );
        if( error )
        {
            // Don't enter interactive mode on error here.
            Throw.DebugAssert( (stack == null && world == null) );
            return false;
        }
        if( interruptibleScope.Alive.IsCancellationRequested )
        {
            stack?.Dispose();
            return false;
        }
        // No current World (not in a Stack directory): we can only display help on the CKli commands.
        if( world == null )
        {
            if( cmdLine.FoundCommand == null && cmdLine.ExpectCommand )
            {
                monitor.Error( $"Unknown command '{cmdLine.InitialAsStringArguments}'." );
            }
            context.Screen.DisplayHelp( _commands.GetForHelp( context.Screen.ScreenType, helpPath, null ),
                                        cmdLine,
                                        (interactiveScreen != null ? null : CKliRootEnv.GlobalOptions?.Invoke()) ?? default,
                                        (interactiveScreen != null ? null : CKliRootEnv.GlobalFlags?.Invoke()) ?? default,
                                        collapsed: string.IsNullOrEmpty( helpPath ) );
            return await FinalizeCommandExecutionAsync( monitor, context, cmdLine, null, false ).ConfigureAwait( false );
        }

        // We are in a World, we have an opened Stack: handles World.Commands.
        return await ExecuteWorldCommandAsync( monitor, context, cmdLine, helpPath, stack!, world, interruptibleScope.Alive ).ConfigureAwait( false );

        static async ValueTask<bool> ExecuteWorldCommandAsync( IActivityMonitor monitor,
                                                               CKliEnv context,
                                                               CommandLineArguments cmdLine,
                                                               string? helpPath,
                                                               StackRepository stack,
                                                               World world,
                                                               CancellationToken scopeAlive )
        {
            try
            {
                if( !world.Commands.TryFindForExecution( monitor, cmdLine, out var worldHelpPath )
                    || cmdLine.FoundCommand == null
                    || cmdLine.HasHelp )
                {
                    if( cmdLine.FoundCommand == null && cmdLine.ExpectCommand && !cmdLine.HasHelp )
                    {
                        monitor.Error( $"Unknown command '{cmdLine.InitialAsStringArguments}'." );
                    }
                    // No luck or the --help is requested.
                    // Displays the help in the context of the World. The World's commands
                    // is extended with the CKli command: the help mixes the 2 kind of commands if
                    // needed (based on the helpPath). If this second TryFindForExecution call
                    // returned an help path, it should be the same or a better help path than
                    // the one from only the CKli commands: use it.
                    // If a world help path has been found, don't display the Global options & flags helps.
                    var actualHelpPath = worldHelpPath ?? helpPath;
                    context.Screen.DisplayHelp( world.Commands.GetForHelp( context.Screen.ScreenType, actualHelpPath, _commands ),
                                                cmdLine,
                                                (worldHelpPath != null || context.Screen is InteractiveScreen ? null : CKliRootEnv.GlobalOptions?.Invoke()) ?? default,
                                                (worldHelpPath != null || context.Screen is InteractiveScreen ? null : CKliRootEnv.GlobalFlags?.Invoke()) ?? default,
                                                collapsed: string.IsNullOrEmpty( actualHelpPath ) );
                    return await FinalizeCommandExecutionAsync( monitor, context, cmdLine, stack, cmdLine.HasHelp ).ConfigureAwait( false );
                }
                // We have a plugin command (and no --help).
                Throw.DebugAssert( "This cannot be a CKli command: we'd have located it initially.", cmdLine.FoundCommand.PluginTypeInfo != null );
                if( cmdLine.FoundCommand.IsDisabled )
                {
                    monitor.Error( $"Command '{cmdLine.FoundCommand.CommandPath}' exists but its type '{cmdLine.FoundCommand.PluginTypeInfo.TypeName}' is disabled in plugin '{cmdLine.FoundCommand.PluginTypeInfo.Plugin.FullPluginName}'." );
                    return await FinalizeCommandExecutionAsync( monitor, context, cmdLine, stack, false ).ConfigureAwait( false );
                }
                // We are executing a World's plugin command. We use the World as an internal vehicle for
                // the executing command exposed by the PrimaryPluginContext.
                world.SetExecutingCommand( cmdLine.FoundCommand, scopeAlive );
                return await ExecuteCommandAsync( monitor, context, cmdLine, stack, scopeAlive ).ConfigureAwait( false );
            }
            finally
            {
                stack?.Dispose();
            }
        }
    }

    static async ValueTask<bool> ExecuteCommandAsync( IActivityMonitor monitor,
                                                      CKliEnv context,
                                                      CommandLineArguments cmdLine,
                                                      StackRepository? initialStack,
                                                      CancellationToken scopeAlive )
    {
        Throw.DebugAssert( cmdLine.FoundCommand != null );
        var result = await DoExecuteAsync( monitor, context, cmdLine, scopeAlive ).ConfigureAwait( false );
        return await FinalizeCommandExecutionAsync( monitor, context, cmdLine, initialStack, result ).ConfigureAwait( false );

        static async Task<bool> DoExecuteAsync( IActivityMonitor monitor, CKliEnv context, CommandLineArguments cmdLine, CancellationToken scopeAlive )
        {
            Throw.DebugAssert( cmdLine.FoundCommand != null );
            bool success;
            try
            {
                success = await cmdLine.FoundCommand.HandleCommandAsync( monitor, context, cmdLine, scopeAlive ).ConfigureAwait( false );
                // The following result handling doesn't throw. We execute it here because on exception it is useless
                // to analyze the command line.
                if( !scopeAlive.IsCancellationRequested )
                {
                    if( !cmdLine.IsClosed )
                    {
                        if( success )
                        {
                            // The command line has not been closed but the command handler returned true, it is buggy.
                            // We return false (even if the handler claimed to be successful).
                            monitor.Error( $"""
                            The command '{cmdLine.FoundCommand.CommandPath}' implementation in '{cmdLine.FoundCommand.PluginTypeInfo?.TypeName ?? "CKli"}' is buggy.
                            The command line MUST be closed before executing the command.
                            """ );
                            success = false;
                        }
                        else
                        {
                            // The command failed and the command line has not been closed: this indicates a bad argument/option value
                            // so we display the command help.
                            // Before we must clear any remaining arguments otherwise we may display
                            // a misleading remaining arguments message.
                            cmdLine.CloseAndForgetRemainingArguments();
                            context.Screen.DisplayHelp( [new CommandHelp( context.Screen.ScreenType, cmdLine.FoundCommand )], cmdLine, default, default );
                        }
                    }
                    else if( cmdLine.RemainingCount > 0 )
                    {
                        // The command line has been closed and there are remaining arguments.
                        // If the command handler returned true, it is buggy.
                        if( success )
                        {
                            monitor.Error( $"""
                            The command '{cmdLine.FoundCommand.CommandPath}' implementation in '{cmdLine.FoundCommand.PluginTypeInfo?.TypeName ?? "CKli"}' is buggy.
                            Arguments remains in the command line but the command handler returned true.
                            """ );
                            // We consider that this is an error.
                            success = false;
                        }
                        // This displays the lovely header with remaining arguments.
                        context.Screen.DisplayHelp( [new CommandHelp( context.Screen.ScreenType, cmdLine.FoundCommand )], cmdLine, default, default );
                    }
                }
            }
            catch( OperationCanceledException ex ) when ( ex.CancellationToken == scopeAlive )
            {
                // A SIGINT or SIGTERM. No need to log.
                success = false;
            }
            catch( Exception ex )
            {
                using( monitor.OpenError( $"Unexpected error in command '{cmdLine.InitialAsStringArguments}'." ) )
                {
                    monitor.Error( ex );
                }
                success = false;
            }
            // Not very elegant trick to cleanup 'ckli log' log files.
            if( success && cmdLine.FoundCommand is CKliLog )
            {
                CKliRootEnv.OnSuccessfulCKliLogCommand();
            }
            else
            {
                CKliRootEnv.OnAnyOtherCommandAndSuccess();
            }
            return success;
        }
    }

    static ValueTask<bool> FinalizeCommandExecutionAsync( IActivityMonitor monitor,
                                                          CKliEnv context,
                                                          CommandLineArguments cmdLine,
                                                          StackRepository? initialStack,
                                                          bool success )
    {
        if( initialStack != null )
        {
            if( success )
            {
                initialStack.Close( monitor );
            }
            else
            {
                initialStack.Dispose();
            }
        }
        context.Screen.OnCommandExecuted( success, cmdLine );
        if( context.Screen is InteractiveScreen interactive )
        {
            // Always handle the current log file: this avoids saving the
            // log file for "ckli log" or help display.
            CKliRootEnv.OnInteractiveCommandExecuted( cmdLine );
            // If we are initiating the interactive mode, enter its loop:
            // this will return with the "exit" command.
            if( interactive.PreviousScreen == null )
            {
                return new ValueTask<bool>( interactive.RunInteractiveAsync( monitor, cmdLine, success ) );
            }
        }
        return ValueTask.FromResult( success );
    }
}
