using CK.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace CKli.Core;

/// <summary>
/// The screen of the "--json" flag: nothing is rendered while the command runs, a single JSON document
/// describes its outcome:
/// <code>
/// {
///   "command": "status",
///   "success": true,
///   "data": { ... },
///   "messages": [ { "level": "Warn", "text": "..." } ],
///   "display": [ "..." ]
/// }
/// </code>
/// <list type="bullet">
///   <item>"command" is the path of the executed command (null when no command has been found).</item>
///   <item>"success" is false until the command has been executed.</item>
///   <item>"data" is the object that the command builds with <see cref="SetData(string, JsonNode?)"/> and
///   <see cref="AppendData(string, JsonNode?)"/>. It is always present (empty when the command sets nothing).</item>
///   <item>"messages" are the persistent logs that the other screens display: errors, warnings and the
///   <see cref="ScreenType.ScreenTag"/> logs.</item>
///   <item>"display" is present only when something has been <see cref="Display">displayed</see>: a command that
///   supports the "--json" flag never displays, this is the plain text of what the generic code displays
///   (the help of a command line that cannot be handled for instance) so that nothing is lost.</item>
/// </list>
/// <para>
/// The CLI selects this screen at startup when <see cref="CommandLineArguments.HasJsonFlag"/> is true: the
/// command line has not been handled yet but nothing must reach the console before the document. The flag itself
/// is a flag of the commands that support it (<see cref="FlagName"/>, <see cref="FlagDescription"/>): it is left in
/// the command line of the other ones and is reported as an unexpected argument.
/// </para>
/// <para>
/// A command checks its flag with <see cref="CKliEnv.CheckJsonFlag(IActivityMonitor, bool, out JsonScreen?)"/>.
/// Code that is deeper in a command (or in a plugin that reacts to a command) tests whether the screen
/// <c>is JsonScreen</c>.
/// </para>
/// <para>
/// This screen is thread safe: parallel operations can add data and messages concurrently.
/// </para>
/// </summary>
public sealed class JsonScreen : IScreen
{
    /// <summary>
    /// The "--json" flag name.
    /// </summary>
    public const string FlagName = "--json";

    /// <summary>
    /// The description of the "--json" flag that the commands that support it share.
    /// </summary>
    public const string FlagDescription = """
                                          Writes a JSON document (command, success, data, messages) instead of the screen display.
                                          """;

    static readonly JsonSerializerOptions _options = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    readonly Lock _lock;
    readonly JsonObject _data;
    readonly JsonArray _messages;
    readonly List<string> _display;
    readonly bool _writeToConsole;
    string? _command;
    bool _success;

    /// <summary>
    /// Initializes a new JSON screen that writes nothing: <see cref="ToString()"/> returns the document.
    /// </summary>
    public JsonScreen()
        : this( false )
    {
    }

    internal JsonScreen( bool writeToConsole )
    {
        _writeToConsole = writeToConsole;
        _lock = new Lock();
        _data = new JsonObject();
        _messages = new JsonArray();
        _display = new List<string>();
    }

    /// <inheritdoc />
    public ScreenType ScreenType => ScreenType.Default;

    /// <inheritdoc />
    public int Width => IScreen.MaxScreenWidth;

    /// <summary>
    /// Sets (or replaces) a property of the "data" object.
    /// </summary>
    /// <param name="name">The property name.</param>
    /// <param name="value">The value. It must not belong to another node.</param>
    public void SetData( string name, JsonNode? value )
    {
        lock( _lock )
        {
            _data[name] = value;
        }
    }

    /// <summary>
    /// Appends an item to an array property of the "data" object. The array is created when it doesn't exist.
    /// </summary>
    /// <param name="arrayName">The array property name.</param>
    /// <param name="item">The item to append. It must not belong to another node.</param>
    public void AppendData( string arrayName, JsonNode? item )
    {
        lock( _lock )
        {
            if( _data[arrayName] is not JsonArray a )
            {
                _data[arrayName] = a = new JsonArray();
            }
            a.Add( item );
        }
    }

    /// <summary>
    /// Collects the plain text of the renderable in the "display" array: a command that supports the
    /// "--json" flag doesn't display, it sets <see cref="SetData(string, JsonNode?)">data</see>.
    /// </summary>
    /// <param name="renderable">The renderable.</param>
    /// <param name="newLine">Ignored.</param>
    public void Display( IRenderable renderable, bool newLine = true )
    {
        var text = ToText( renderable );
        if( text.Length > 0 )
        {
            lock( _lock )
            {
                _display.Add( text );
            }
        }
    }

    /// <summary>
    /// Collects a message.
    /// </summary>
    /// <param name="level">The log level.</param>
    /// <param name="text">The message text.</param>
    public void ScreenLog( LogLevel level, string text )
    {
        lock( _lock )
        {
            _messages.Add( CreateMessage( level, text ) );
        }
    }

    /// <summary>
    /// Creates a <c>{ "level": "...", "text": "..." }</c> message object: the shape of the "messages" items,
    /// that a command can reuse for the messages it collects itself (the warnings and errors of a build for
    /// instance).
    /// </summary>
    /// <param name="level">The log level (its <see cref="LogLevel.Mask"/> is applied).</param>
    /// <param name="text">The message text.</param>
    /// <returns>A new message object.</returns>
    public static JsonObject CreateMessage( LogLevel level, string text )
    {
        return new JsonObject
        {
            ["level"] = (level & LogLevel.Mask).ToString(),
            ["text"] = text
        };
    }

    void IScreen.OnLog( LogLevel level, string? text, bool isOpenGroup ) { }

    void IScreen.OnParallelText( string text ) { }

    void IScreen.OnCommandExecuted( bool success, CommandLineArguments cmdLine )
    {
        lock( _lock )
        {
            _success = success;
            _command = cmdLine.FoundCommand?.CommandPath;
        }
    }

    void IScreen.Close()
    {
        if( _writeToConsole )
        {
            var document = ToString();
            var original = Console.OutputEncoding;
            Console.OutputEncoding = new UTF8Encoding( false );
            Console.Out.WriteLine( document );
            Console.Out.Flush();
            Console.OutputEncoding = original;
        }
    }

    InteractiveScreen? IScreen.TryCreateInteractive( IActivityMonitor monitor, CKliEnv context )
    {
        monitor.Error( $"The '{FlagName}' flag doesn't support interactive mode." );
        return null;
    }

    /// <summary>
    /// Returns the JSON document.
    /// </summary>
    /// <returns>The JSON document.</returns>
    public override string ToString()
    {
        lock( _lock )
        {
            var doc = new JsonObject
            {
                ["command"] = _command,
                ["success"] = _success,
                ["data"] = _data.DeepClone(),
                ["messages"] = _messages.DeepClone()
            };
            if( _display.Count > 0 )
            {
                var d = new JsonArray();
                foreach( var t in _display ) d.Add( t );
                doc["display"] = d;
            }
            return doc.ToJsonString( _options );
        }
    }

    /// <summary>
    /// Renders a renderable as plain text without trailing white spaces: the lines are separated by '\n' and
    /// there is no leading or trailing empty line.
    /// <para>
    /// This is how a renderable that has no structured JSON counterpart (the body of an issue for instance)
    /// appears in the JSON document.
    /// </para>
    /// </summary>
    /// <param name="renderable">The renderable.</param>
    /// <returns>The plain text.</returns>
    public static string ToText( IRenderable renderable )
    {
        var lines = renderable.RenderAsString().Split( '\n' ).Select( l => l.TrimEnd() );
        return string.Join( '\n', lines ).Trim( '\n' );
    }
}
