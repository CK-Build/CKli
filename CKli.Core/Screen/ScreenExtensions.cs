using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Nodes;

namespace CKli.Core;

/// <summary>
/// Extends <see cref="IScreen"/>.
/// </summary>
public static class ScreenExtensions
{
    /// <summary>
    /// Helper that provides the <see cref="ScreenType"/> to build a renderable and displays it.
    /// </summary>
    /// <param name="screen">This screen.</param>
    /// <param name="renderable">The renderable factory.</param>
    /// <param name="newLine">False to not append a new line after the renderable.</param>
    public static void Display( this IScreen screen, Func<ScreenType, IRenderable> renderable, bool newLine = true )
    {
        screen.Display( renderable( screen.ScreenType ), newLine );
    }

    /// <summary>
    /// Displays the command helps on the screen. See <see cref="CreateDisplayHelpHeader"/> and <see cref="CreateDisplayHelp"/>.
    /// </summary>
    /// <param name="screen"></param>
    /// <param name="commands"></param>
    /// <param name="cmdLine"></param>
    /// <param name="globalOptions"></param>
    /// <param name="globalFlags"></param>
    public static void DisplayHelp( this IScreen screen,
                                    List<CommandHelp> commands,
                                    CommandLineArguments cmdLine,
                                    ImmutableArray<(ImmutableArray<string> Names, string Description, bool Multiple)> globalOptions = default,
                                    ImmutableArray<(ImmutableArray<string> Names, string Description)> globalFlags = default,
                                    bool collapsed = false )
    {
        var h = CreateDisplayHelp( screen.ScreenType,
                                   screen is InteractiveScreen,
                                   commands,
                                   cmdLine,
                                   globalOptions,
                                   globalFlags,
                                   collapsed );
        screen.Display( h );
    }

    /// <summary>
    /// Renders the <see cref="CommandLineArguments.GetRemainingArguments()"/> only if it is not empty and 
    /// <see cref="CommandLineArguments.HasHelp"/> is false.
    /// <para>
    /// Public for tests.
    /// </para>
    /// </summary>
    /// <param name="screenType">The screen type.</param>
    /// <param name="cmdLine">The command line that should have remaining arguments.</param>
    /// <returns>The renderable. May be <see cref="ScreenType.Unit"/>.</returns>
    public static IRenderable CreateDisplayHelpHeader( ScreenType screenType, CommandLineArguments cmdLine )
    {
        IRenderable header = screenType.Unit;
        if( !cmdLine.HasHelp && cmdLine.RemainingCount > 0 && cmdLine.IsClosed )
        {
            var args = cmdLine.GetRemainingArguments();
            header = screenType.Text( "Arguments:" ).Box()
                        .AddRight( args.Select(
                                    r => screenType.Text( r.Remaining
                                                            ? (r.Argument.Length > 1
                                                                ? $"{r.Argument}{Environment.NewLine}└{new string( '─', r.Argument.Length-2)}┘"
                                                                : $"{r.Argument}{Environment.NewLine}^"
                                                              )
                                                            : r.Argument,
                                                          r.Remaining
                                                            ? new TextStyle( TextEffect.Invert )
                                                            : new TextStyle( ConsoleColor.DarkGreen, ConsoleColor.Black ) )
                                                    .Box( marginLeft: 1, foreColor: ConsoleColor.DarkRed ) ) )
                        .AddBelow( screenType.EmptyString );
        }

        return header;
    }

    /// <summary>
    /// Creates renderable for a list of command helps, optionally followed by global options and flags.
    /// </summary>
    /// <remarks>
    /// Public for tests.
    /// </remarks>
    /// <param name="screenType">The screen type.</param>
    /// <param name="isInteractiveScreen">
    /// True if the screen is in interactive mode.
    /// In interactive mode, help is displayed only if explicitly required (the header is always displayed).
    /// </param>
    /// <param name="commands">The command helps to display.</param>
    /// <param name="cmdLine">The current command line.</param>
    /// <param name="globalOptions">The global options.</param>
    /// <param name="globalFlags">The global flags.</param>
    /// <param name="collapsed">
    /// True for the top level help (no help path): one line per command or namespace, no arguments,
    /// options nor flags, and the child names below a namespace. The global options and flags are
    /// then condensed on a single line unless <see cref="CommandLineArguments.HasGlobalHelp"/> is true.
    /// </param>
    public static IRenderable CreateDisplayHelp( ScreenType screenType,
                                                 bool isInteractiveScreen,
                                                 List<CommandHelp> commands,
                                                 CommandLineArguments cmdLine,
                                                 ImmutableArray<(ImmutableArray<string> Names, string Description, bool Multiple)> globalOptions,
                                                 ImmutableArray<(ImmutableArray<string> Names, string Description)> globalFlags,
                                                 bool collapsed = false )
    {
        IRenderable head = commands.Count == 1
                                ? CreateDisplayHelpHeader( screenType, cmdLine )
                                : screenType.Unit;
        // In interactive mode, help is displayed only if explicitly required.
        isInteractiveScreen |= cmdLine.HasInteractiveArgument;
        if( isInteractiveScreen && !cmdLine.HasHelp )
        {
            return head;
        }

        // Layout:
        // > command path <name1> <name2>   Description
        // |      <name1>                   Description
        // |      <name2>                   Description
        // |     Options:                   
        // |        --opt, -o               [Multiple] Description on
        // |                                more than one line.
        // |        --opt2                  Description
        // |     Flags:                     
        // |        --flag, -f              Description
        // 
        int minFirstCol = 0;
        // Collapsed: no blank line between the entries, the "> "/"│" gutter already separates them.
        var helps = screenType.Unit.AddBelow( commands.Select( c => collapsed
                                                                    ? new Collapsable( RenderCollapsed( c, ref minFirstCol ) )
                                                                    : new Collapsable( RenderCommand( c, ref minFirstCol )
                                                                                        .AddBelow( screenType.EmptyString ) ) ) );

        // In the collapsed help the global options and flags are a single line: they are the same
        // for every command and never what the user came looking for.
        if( collapsed && !cmdLine.HasGlobalHelp )
        {
            if( !globalOptions.IsDefaultOrEmpty || !globalFlags.IsDefaultOrEmpty )
            {
                var names = globalOptions.IsDefaultOrEmpty
                                ? Enumerable.Empty<string>()
                                : globalOptions.Select( o => string.Join( '|', o.Names ) + " <value>" );
                if( !globalFlags.IsDefaultOrEmpty )
                {
                    names = names.Concat( globalFlags.Select( f => string.Join( '|', f.Names ) ) );
                }
                helps = helps.AddBelow( screenType.EmptyString )
                             .AddBelow( screenType.Text( "Global:" ).Box( marginRight: 1 )
                                                  .AddRight( screenType.Text( string.Join( ", ", names ) ) ) )
                             .AddBelow( screenType.Text( """Use "--help --global" to detail them.""",
                                                         TextEffect.Italic ).Box( marginLeft: 8 ) );
            }
        }
        else
        {
            if( !globalOptions.IsDefaultOrEmpty )
            {
                helps = helps.AddBelow( screenType.Text( "Global options:" ) )
                             .AddBelow( CommandHelp.ToRenderableOptions( screenType, globalOptions )
                                            .Select( o => o.Names.Box( marginLeft: 1 ).AddRight( o.Description ) ) );
            }
            if( !globalFlags.IsDefaultOrEmpty )
            {
                helps = helps.AddBelow( screenType.Text( "Global flags:" ) )
                             .AddBelow( CommandHelp.ToRenderableFlags( screenType, globalFlags )
                                            .Select( f => f.Names.Box( marginLeft: 1 ).AddRight( f.Description ) ) );

            }
        }
        helps = TableLayout.Create( helps, new ColumnDefinition( minWidth: 2 + minFirstCol ) );
        return head.AddBelow( helps );

        // Layout:
        // > command path <name1>           Summary on one line.
        // > namespace                      Summary on one line.
        // |    child1, child2, child3
        static IRenderable RenderCollapsed( CommandHelp c, ref int minFirstCol )
        {
            IRenderable head = c.CommandPathAndArgs.Box( marginRight: 1 );
            if( head.Width > minFirstCol ) minFirstCol = head.Width;
            head = head.AddRight( c.Summary );
            if( c.ChildNames != null )
            {
                head = head.AddBelow( c.ChildNames.Box( marginLeft: 3 ) );
            }
            return head;
        }

        static IRenderable RenderCommand( CommandHelp c, ref int minFirstCol )
        {
            IRenderable head = c.CommandPathAndArgs.Box( marginRight: 1 );
            if( head.Width > minFirstCol ) minFirstCol = head.Width;

            head = head.AddRight( c.Description )
                       .AddBelow( c.Arguments.Select( a => a.Name.Box( marginLeft: 2, marginRight: 1 ).AddRight( a.Description ) ) );

            if( c.Options.Length > 0 )
            {
                head = head.AddBelow( c.ScreenType.Text( "Options:" ).Box( marginLeft: 2 ) )
                           .AddBelow( c.Options.Select( o => o.Names.Box( marginLeft: 3, marginRight: 1 ).AddRight( o.Description ) ) );
            }
            if( c.Flags.Length > 0 )
            {
                head = head.AddBelow( c.ScreenType.Text( "Flags:" ).Box( marginLeft: 2 ) )
                           .AddBelow( c.Flags.Select( f => f.Names.Box( marginLeft: 3, marginRight: 1 ).AddRight( f.Description ) ) );
            }
            if( c.HelpLinks.Length > 0 )
            {
                head = head.AddBelow( c.ScreenType.Text( "See:" ).Box( marginLeft: 2 ) )
                           .AddBelow( c.HelpLinks.Select( l => l.Box( marginLeft: 3 ) ) );
            }
            return head;
        }

    }

    internal static void DisplayPluginInfo( this IScreen screen, string headerText, List<World.DisplayInfoPlugin>? infos )
    {
        // { "header": "...", "plugins": [ { "name": "Build", "fullName": "CKli.Build.Plugin", "status": "...",
        //   "version": "1.0.0" (null for a source plugin), "configuration": "<Build />", "message": "..." } ] }
        // "plugins" is null when the World is loaded without its plugins.
        if( screen is JsonScreen json )
        {
            json.SetData( "header", headerText );
            json.SetData( "plugins", infos == null
                                        ? null
                                        : new JsonArray( infos.Select( i => (JsonNode)new JsonObject
                                        {
                                            ["name"] = i.ShortName,
                                            ["fullName"] = i.FullName,
                                            ["status"] = i.Status.GetTextStatus(),
                                            ["version"] = i.Version?.Version?.ToString(),
                                            ["configuration"] = i.Configuration?.ToString(),
                                            ["message"] = i.Message != null ? JsonScreen.ToText( i.Message ) : null
                                        } ).ToArray() ) );
            return;
        }
        var s = screen.ScreenType;
        IRenderable display = s.Text( headerText );
        if( infos != null )
        {
            // Layout: a 2 columns table, so that the ShortName and the Xml align across the plugins.
            // > ShortName       | <Xml>
            // |   TextStatus    |
            // |   Version       |
            // |   <Message>
            //
            // The Message row takes the whole line. Nothing declares that: TableLayout splits a row
            // into cells only when it is a HorizontalContent (see its ApplyHOrV), and this row is a
            // VerticalContent so it is a single cell.

            display = display.AddBelow(
                s.EmptyString,
                s.Unit.AddBelow(
                        infos.Select(
                            i => new Collapsable( s.Text( i.ShortName )
                                                   .AddBelow(
                                                       s.Text( i.Status.GetTextStatus() ).Box( i.Status.GetStatusColor() )
                                                        .AddBelow( s.Text( i.Version?.Version?.ToString() ?? "<source>", TextEffect.Italic ) )
                                                        .Box( paddingLeft: 3 ) )
                                                   .Box( paddingRight: 3 )
                                                   .AddRight( s.Text( i.Configuration?.ToString() ).Collapsable() )
                                                   .AddBelow( i.Message?.Box( paddingLeft: 3, foreColor: ConsoleColor.Yellow ) ) ) ) )
                      .TableLayout() );
        }
        screen.Display( display );
    }

    /// <summary>
    /// Called after a command execution. Default implementation does nothing on help
    /// and displays a green "❰✓❱" on success and a red "❌ Failed" on error.
    /// </summary>
    /// <param name="screen">The screen.</param>
    /// <param name="success">Whether the command succeeded or not.</param>
    /// <param name="cmdLine">The command line (with its <see cref="CommandLineArguments.FoundCommand"/>).</param>
    internal static void DisplayCommandSuccessOrFailure( IScreen screen, bool success, CommandLineArguments cmdLine )
    {
        if( !cmdLine.HasHelp )
        {
            if( success )
            {
                screen.Display( screen.ScreenType.Text( "❰✓❱", ConsoleColor.Black, ConsoleColor.DarkGreen ) );
            }
            else
            {
                screen.Display( screen.ScreenType.Text( "❌ Failed", ConsoleColor.Black, ConsoleColor.Red ) );
            }
        }
    }

    /// <summary>
    /// Creates a success message with a green checkmark icon.
    /// </summary>
    public static IRenderable SuccessMessage( this ScreenType s, string message )
        => s.Text( "❰✓❱", ConsoleColor.Black, ConsoleColor.DarkGreen ).Box( marginRight: 1 ).AddRight( s.Text( message ) );

    /// <summary>
    /// Creates a warning message with a yellow warning icon.
    /// </summary>
    public static IRenderable WarningMessage( this ScreenType s, string message )
        => s.Text( "⚠", ConsoleColor.Black, ConsoleColor.Yellow ).Box( marginRight: 1 ).AddRight( s.Text( message ) );

    /// <summary>
    /// Creates a labeled field with cyan label and value.
    /// </summary>
    public static IRenderable LabeledField( this ScreenType s, string label, string? value )
        => s.Text( $"{label}:", ConsoleColor.Cyan ).Box( marginRight: 1 ).AddRight( s.Text( value ?? "(none)" ) );

    /// <summary>
    /// Creates a labeled field for a boolean value with checkmark/cross icon.
    /// </summary>
    public static IRenderable BooleanField( this ScreenType s, string label, bool value )
        => s.Text( $"{label}:", ConsoleColor.Cyan ).Box( marginRight: 1 ).AddRight(
            s.Text( value ? "✓ Yes" : "✗ No", value ? ConsoleColor.Green : ConsoleColor.Red ) );

    /// <summary>
    /// Creates a labeled URL field with optional hyperlink.
    /// </summary>
    public static IRenderable UrlField( this ScreenType s, string label, string? url )
    {
        if( url == null ) return s.LabeledField( label, null );
        return s.Text( $"{label}:", ConsoleColor.Cyan ).Box( marginRight: 1 ).AddRight(
            s.Text( url, ConsoleColor.Blue ).HyperLink( new Uri( url ) ) );
    }

    /// <summary>
    /// Creates a labeled date field.
    /// </summary>
    public static IRenderable DateField( this ScreenType s, string label, DateTimeOffset? date )
        => s.LabeledField( label, date?.ToString( "yyyy-MM-dd HH:mm:ss" ) );
}


