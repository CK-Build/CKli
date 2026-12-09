using CK.Core;
using LibGit2Sharp;
using System;

namespace CKli.Core;

/// <summary>
/// The immutable command context reflects the <see cref="CKliRootEnv"/>: <see cref="CKliRootEnv.DefaultCKliEnv"/>
/// should almost always be used unless the default context needs to be overridden. This is the case in tests: 
/// <see cref="ChangeDirectory(NormalizedPath)"/> is used to change the <see cref="CurrentDirectory"/> (and potentially
/// the <see cref="CurrentStackPath"/>).
/// <para>
/// This object is not really immutable: <see cref="StartCommandHandlingLocalTime"/> and <see cref="StartCommandHandlingUtc"/>
/// are internally updated:
/// command handlers use this to rely on a shared time for the currently executed command and <see cref="Committer"/> uses it. 
/// </para>
/// </summary>
public sealed class CKliEnv
{
    readonly IScreen _screen;
    readonly ISecretsStore _secretsStore;
    readonly NormalizedPath _currentDirectory;
    readonly NormalizedPath _currentStackPath;
    string? _ltsName;
    bool _ltsNameComputed;
    DateTimeOffset _startCommandHandlingLocalTime;
    Signature? _committer;

    internal CKliEnv( IScreen screen,
                      ISecretsStore secretsStore,
                      NormalizedPath currentDirectory,
                      NormalizedPath currentStackPath,
                      DateTimeOffset startCommandHandlingLocalTime )
    {
        _screen = screen;
        _secretsStore = secretsStore;
        _currentDirectory = currentDirectory;
        _currentStackPath = currentStackPath;
        _startCommandHandlingLocalTime = startCommandHandlingLocalTime;
    }

    internal void OnStartCommandHandling()
    {
        _startCommandHandlingLocalTime = DateTimeOffset.Now;
    }

    /// <summary>
    /// Initialize a <see cref="CKliEnv"/> that is not the default <see cref="CKliRootEnv.DefaultCKliEnv"/>.
    /// Mainly to support tests.
    /// </summary>
    /// <param name="currentDirectory">Current directory to consider.</param>
    /// <param name="secretsStore">Optional secrets store (overrides the default <see cref="CKliRootEnv.SecretsStore"/>).</param>
    /// <param name="screen">Optional screen (overrides the default <see cref="CKliRootEnv.Screen"/>).</param>
    /// <param name="findCurrentStackPath">
    /// By default, <see cref="StackRepository.FindGitStackPath"/> is used from the current directory to initialize
    /// the <see cref="CurrentStackPath"/>. Setting this to false ignores the current stack path.
    /// </param>
    public CKliEnv( NormalizedPath currentDirectory,
                    ISecretsStore? secretsStore = null,
                    IScreen? screen = null,
                    bool findCurrentStackPath = true )
    {
        Throw.CheckArgument( !currentDirectory.IsEmptyPath );
        _currentDirectory = currentDirectory;
        _secretsStore = secretsStore ?? CKliRootEnv.SecretsStore;
        _screen = screen ?? CKliRootEnv.Screen;
        if( findCurrentStackPath )
        {
            _currentStackPath = StackRepository.FindGitStackPath( currentDirectory );
        }
        _startCommandHandlingLocalTime = DateTimeOffset.Now;
    }

    /// <summary>
    /// Gets the current directory.
    /// </summary>
    public NormalizedPath CurrentDirectory => _currentDirectory;

    /// <summary>
    /// Gets the current <see cref="StackRepository.StackWorkingFolder"/> if <see cref="CurrentDirectory"/> is in a Stack directory
    /// or the <see cref="NormalizedPath.IsEmptyPath"/>.
    /// </summary>
    public NormalizedPath CurrentStackPath => _currentStackPath;

    /// <summary>
    /// Gets the <see cref="WorldName.LTSName"/> if the <see cref="CurrentDirectory"/> is in a LTS folder
    /// ("StackRoot/@ltsName/..."). Null otherwise.
    /// </summary>
    public string? LTSName
    {
        get
        {
            if( !_ltsNameComputed )
            {
                _ltsNameComputed = true;
                // The CurrentStackPath is the "StackRoot/.PublicStack" (or ".PrivateStack") folder: the LTS folder
                // is the part that follows the StackRoot.
                Throw.DebugAssert( "The CurrentStackPath is found from the CurrentDirectory (StackRepository.FindGitStackPath).",
                                   _currentStackPath.IsEmptyPath || _currentDirectory.StartsWith( _currentStackPath.RemoveLastPart(), strict: false ) );
                int idx = _currentStackPath.Parts.Count - 1;
                if( idx > 0 && _currentDirectory.Parts.Count > idx )
                {
                    var candidate = _currentDirectory.Parts[idx];
                    if( WorldName.IsValidLTSName( candidate ) )
                    {
                        _ltsName = candidate;
                    }
                }
            }
            return _ltsName;
        }
    }

    /// <summary>
    /// Gets the secrets store to use.
    /// </summary>
    public ISecretsStore SecretsStore => _secretsStore;

    /// <summary>
    /// Gets the screen to use.
    /// </summary>
    public IScreen Screen => _screen;

    /// <summary>
    /// Gets the renderable unit (from the <see cref="ScreenType"/>).
    /// </summary>
    public IRenderable RenderableUnit => _screen.ScreenType.Unit;

    /// <summary>
    /// Returns a new context with an updated <see cref="CurrentDirectory"/> that is <see cref="NormalizedPath.Combine(NormalizedPath)"/>
    /// with the <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The path. Usually relative but may be absolute.</param>
    /// <returns>A new context.</returns>
    public CKliEnv ChangeDirectory( NormalizedPath path )
    {
        if( path.IsEmptyPath ) return this;
        var currentDirectory = _currentDirectory.Combine( path ).ResolveDots();
        var currentStackPath = StackRepository.FindGitStackPath( currentDirectory );
        return new CKliEnv( _screen, _secretsStore, currentDirectory, currentStackPath, _startCommandHandlingLocalTime );
    }

    /// <summary>
    /// Returns a new context with an updated <see cref="Screen"/>.
    /// </summary>
    /// <param name="screen">The screen to use.</param>
    /// <returns>A new context.</returns>
    public CKliEnv SetScreen( IScreen screen )
    {
        return new CKliEnv( screen, _secretsStore, _currentDirectory, _currentStackPath, _startCommandHandlingLocalTime );
    }

    /// <summary>
    /// Checks the "--json" flag of a command (see <see cref="JsonScreen"/>): when <paramref name="json"/> is true,
    /// the <see cref="Screen"/> must be a <see cref="JsonScreen"/> (the CLI selects it when the command line
    /// contains the flag, a test sets it with <see cref="SetScreen(IScreen)"/>).
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="json">The "--json" flag of the command.</param>
    /// <param name="jsonScreen">The JSON screen when <paramref name="json"/> is true. Null otherwise.</param>
    /// <returns>True on success, false when the screen is not a <see cref="JsonScreen"/>.</returns>
    public bool CheckJsonFlag( IActivityMonitor monitor, bool json, out JsonScreen? jsonScreen )
    {
        jsonScreen = null;
        if( !json ) return true;
        jsonScreen = _screen as JsonScreen;
        if( jsonScreen == null )
        {
            monitor.Error( $"The '{JsonScreen.FlagName}' flag requires the JSON screen (the current screen is a '{_screen.GetType().Name}')." );
            return false;
        }
        return true;
    }

    /// <summary>
    /// Gets the UTC start date and time of the current command handling.
    /// </summary>
    public DateTime StartCommandHandlingUtc => _startCommandHandlingLocalTime.UtcDateTime;

    /// <summary>
    /// Gets the local start date and time of the current command handling.
    /// </summary>
    public DateTimeOffset StartCommandHandlingLocalTime => _startCommandHandlingLocalTime;

    /// <summary>
    /// Gets the git signature of "CKli" ("none" email) with <see cref="Signature.When"/>
    /// that is this <see cref="StartCommandHandlingLocalTime"/>.
    /// <para>
    /// This should be used as the committer identity but may be also used as the author.
    /// </para>
    /// </summary>
    public Signature Committer
    {
        get
        {
            if( _committer == null || _committer.When != _startCommandHandlingLocalTime )
            {
                _committer = new Signature( "CKli", "none", _startCommandHandlingLocalTime );
            }
            return _committer;
        }
    }

    /// <summary>
    /// Overridden to return the current directory.
    /// </summary>
    /// <returns>The <see cref="CurrentDirectory"/>.</returns>
    public override string ToString() => _currentDirectory;
}
