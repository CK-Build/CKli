using CK.Core;
using CK.Monitoring;
using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.Core;

/// <summary>
/// The root environment is in charge of the <see cref="AppLocalDataPath"/> and to provide a <see cref="ISecretsStore"/>.
/// It may be extended in the future to handle other basic locally configurable aspect but currently it has all what we need.
/// This must be initialized before anything can be done with the <see cref="StackRepository"/>.
/// <para>
/// This is a static class. Tests use the <see cref="Initialize"/> instance name to isolate their
/// <see cref="AppLocalDataPath"/> from the regular run environment ("CKli"), and set
/// <see cref="IsTestRun"/> so that the few behaviors that must differ under a test harness can be
/// detected reliably (never by sniffing paths or instance names).
/// </para>
/// <para>
/// This captures the initial <see cref="Environment.CurrentDirectory"/> and initializes the <see cref="GrandOutput.Default"/> if it is
/// not already initialized (tests that have already configured the GrandOutput.Default continue to use the test context).
/// </para>
/// </summary>
public static partial class CKliRootEnv
{
    static NormalizedPath _appLocalDataPath;
    static ISecretsStore? _secretsStore;
    static IScreen? _screen;
    static NormalizedPath _currentDirectory;
    static NormalizedPath _currentStackPath;
    static CKliEnv? _defaultCommandContext;
    static bool? _shouldDeletePureCKliLogFile;
    static bool _isTestRun;

    /// <summary>
    /// Initializes the CKli environment.
    /// This ensures that the <see cref="GrandOutput.Default"/> is initialized.
    /// </summary>
    /// <param name="instanceName">
    /// A suffix appended to "CKli-" to obtain the <see cref="AppLocalDataPath"/> folder name (null uses "CKli").
    /// Test harnesses use this to isolate their local data; it carries no semantics, use
    /// <paramref name="isTestRun"/> to state that this is a test run.
    /// </param>
    /// <param name="arguments">Optional arguments. when provided, this handles the <c>--screen</c> option.</param>
    /// <param name="screen">Optional <see cref="StringScreen"/> to use or <see cref="NoScreen"/>.</param>
    /// <param name="findCurrentStackPath">
    /// By default, <see cref="StackRepository.FindGitStackPath"/> is used from the current directory to initialize
    /// the <see cref="CurrentStackPath"/>. Setting this to false ignores the current stack path.
    /// </param>
    /// <param name="isTestRun">
    /// True when a test harness is driving CKli: see <see cref="IsTestRun"/>.
    /// Only test harnesses set this. The CKli CLI never does.
    /// </param>
    public static void Initialize( string? instanceName = null,
                                   CommandLineArguments? arguments = null,
                                   IScreen? screen = null,
                                   bool findCurrentStackPath = true,
                                   bool isTestRun = false )
    {
        Throw.CheckState( "Initialize can be called only once.", _appLocalDataPath.IsEmptyPath );
        _isTestRun = isTestRun;
        _appLocalDataPath = Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create ),
                                          instanceName == null ? "CKli" : $"CKli-{instanceName}" );
        // To handle logs, we first must determine if we are in a Stack. If this is the case, then the Logs/ folder
        // will be .[Public|PrivateStack]/Logs, else the log will be in _appLocalDataPath/Out-of-Stack-Logs/.
        _currentDirectory = Environment.CurrentDirectory;
        if( findCurrentStackPath )
        {
            _currentStackPath = StackRepository.FindGitStackPath( _currentDirectory );
        }
        _screen = screen ?? CreateScreen( arguments );

        InterruptibleScope.Initialize();
        InitializeMonitoring( _screen, _currentDirectory, _currentStackPath );
        NormalizedPath configFilePath = GetConfigPath();
        try
        {
            if( !File.Exists( configFilePath ) )
            {
                SetAndWriteDefaultConfig();
            }
            else
            {
                var lines = File.ReadAllLines( configFilePath );
                if( lines.Length == 1 )
                {
                    var secretsStoreTypeName = lines[0];
                    var secretsStoreType = Type.GetType( secretsStoreTypeName, throwOnError: false );
                    if( secretsStoreType == null )
                    {
                        Console.WriteLine( $"Unable to locate type '{secretsStoreTypeName}'. Using default DotNetUserSecretsStore." );
                        secretsStoreType = typeof( DotNetUserSecretsStore );
                    }
                    _secretsStore = (ISecretsStore)Activator.CreateInstance( secretsStoreType )!;
                }
                else
                {
                    _screen.ScreenLog( LogLevel.Warn, $"""
                    Invalid '{configFilePath}':
                    {lines.Concatenate( Environment.NewLine )}
                    Resetting it to default values.
                    """ );
                    SetAndWriteDefaultConfig();
                }
            }
        }
        catch( DirectoryNotFoundException )
        {
            Directory.CreateDirectory( _appLocalDataPath );
            SetAndWriteDefaultConfig();
        }
        catch( Exception ex )
        {
            _screen.ScreenLog( LogLevel.Warn, $"""
                Error while initializing CKliRootEnv:
                {CKExceptionData.CreateFrom( ex )}
                Resetting the '{configFilePath}' to default values.
                """ );
            SetAndWriteDefaultConfig();
        }

        _defaultCommandContext = new CKliEnv( _screen, _secretsStore, _currentDirectory, _currentStackPath, DateTimeOffset.MinValue );

        [MemberNotNull( nameof( _secretsStore ) )]
        static void SetAndWriteDefaultConfig()
        {
            _secretsStore = new DotNetUserSecretsStore();
            WriteConfiguration( null );
        }

        static IScreen CreateScreen( CommandLineArguments? arguments )
        {
            // The "--json" flag wins: nothing but the JSON document must reach the console.
            if( arguments != null && arguments.HasJsonFlag )
            {
                return new JsonScreen( writeToConsole: true );
            }
            bool forceAnsi = false;
            var optScreen = arguments?.ScreenOption;
            if( optScreen != null )
            {
                if( optScreen.Equals( "no-color", StringComparison.OrdinalIgnoreCase )
                    || optScreen.Equals( "no_color", StringComparison.OrdinalIgnoreCase ) )
                {
                    return new ConsoleScreen();
                }
                if( optScreen.Equals( "none", StringComparison.OrdinalIgnoreCase ) )
                {
                    return new NoScreen();
                }
                forceAnsi = optScreen.Equals( "force-ansi", StringComparison.OrdinalIgnoreCase );
            }
            // Applying https://no-color.org/
            bool ansiConsole = forceAnsi || string.IsNullOrEmpty( Environment.GetEnvironmentVariable( "NO_COLOR" ) );
            uint? originalConsoleMode = null;
            if( ansiConsole )
            {
                (ansiConsole, originalConsoleMode) = AnsiDetector.TryEnableAnsiColorCodes();
            }
            IScreen s = forceAnsi || ansiConsole ? new AnsiScreen( originalConsoleMode ) : new ConsoleScreen();
            return s;
        }

        static void InitializeMonitoring( IScreen screen, NormalizedPath currentDirectory, NormalizedPath currentStackPath )
        {
            // If the logging is already configured, we do nothing (except logging this first initialization).
            GrandOutput? go = GrandOutput.Default;
            if( go == null )
            {
                if( LogFile.RootLogPath == null )
                {
                    LogFile.RootLogPath = currentStackPath.IsEmptyPath
                                            ? CKliRootEnv.AppLocalDataPath.AppendPart( "Out-of-Stack-Logs" )
                                            : currentStackPath.AppendPart( "Logs" );
                }
                ActivityMonitor.DefaultFilter = LogFilter.Diagnostic;
                go = GrandOutput.EnsureActiveDefault( new GrandOutputConfiguration()
                {
                    Handlers = { new CK.Monitoring.Handlers.TextFileConfiguration { Path = "Text", MaximumTotalKbToKeep = 2 * 1024 /*2 MBytes */ } }
                } );
            }
            else
            {
                ActivityMonitor.StaticLogger.Info( $"""
                        Initializing CKliRootEnv:
                        CurrentDirectory = '{currentDirectory}'
                        AppLocalDataPath = '{CKliRootEnv.AppLocalDataPath}'
                        """ );
            }
        }
    }

    /// <summary>
    /// Should be called before leaving the application.
    /// This dispose the GrandOutput.Default and removes 'ckli log' or 'ckli -?' text
    /// log files.
    /// </summary>
    public static async Task CloseAsync( IActivityMonitor monitor, CommandLineArguments arguments )
    {
        CheckInitialized();
        _screen.Close();
        if( _secretsStore is IDisposable d ) d.Dispose();
        var defaultOutput = GrandOutput.Default;
        if( defaultOutput != null )
        {
            // Before disposing, posts the suppression of the current log file if it
            // must be suppressed and removes the Text handler to avoid "closing GrandOutput" useless log.
            var logCloser = new TextLogFileCloser( ShouldDeleteCurrentLogFile( arguments ), deactivateTextHandler: true );
            defaultOutput.Sink.Submit( logCloser );
            await logCloser.Completion.ConfigureAwait( false );
            await defaultOutput.DisposeAsync().ConfigureAwait( false );
        }
    }

    static bool ShouldDeleteCurrentLogFile( CommandLineArguments arguments )
    {
        // We have a choice here:
        // - By checking is true, we remove the log file if ONLY 'ckli log' has been called.
        // - By checking is not false (ie. true or null), we remove a log file when no command
        //   has been executed: calls to help or to command with argument errors are not logged.
        //
        // Currently we chose to forget help only, keeping a log with command argument errors.
        //
        return _shouldDeletePureCKliLogFile is true
                    || (_shouldDeletePureCKliLogFile is not false && arguments.HasHelp);
    }

    internal static void OnSuccessfulCKliLogCommand() => _shouldDeletePureCKliLogFile ??= true;

    internal static void OnAnyOtherCommandAndSuccess() => _shouldDeletePureCKliLogFile = false;

    internal static void OnInteractiveCommandExecuted( CommandLineArguments arguments )
    {
        var defaultOutput = GrandOutput.Default;
        if( defaultOutput != null )
        {
            // We fire & forget here because we can (and avoid an async context): this uses the capability
            // of the Text sink handler to forget the current file: the file won't appear at all on the
            // file system. If a "ckli log" is emitted, the previous one will be found.
            bool suppressFile = ShouldDeleteCurrentLogFile( arguments );
            _shouldDeletePureCKliLogFile = null;
            defaultOutput.Sink.Submit( new TextLogFileCloser( suppressFile, deactivateTextHandler: false ) );
        }
    }

    /// <summary>
    /// Throws an <see cref="InvalidOperationException"/> if <see cref="Initialize"/> has not been called.
    /// </summary>
    [MemberNotNull( nameof( _screen ) )]
    public static void CheckInitialized() => Throw.CheckState( "CKliRootEnv.Initialize() must have been called before.", _screen != null );

    /// <summary>
    /// Gets whether a test harness is driving CKli (set by <see cref="Initialize"/>).
    /// <para>
    /// A few behaviors must differ under a test harness: cloning a stack inside another stack is allowed
    /// (a test's cloned folder regularly lives inside the stack being tested) and the relocation that
    /// normally protects against it is disabled.
    /// </para>
    /// <para>
    /// This must NEVER be inferred from the current directory, the <see cref="InstanceName"/> or the loaded
    /// assemblies: only the harness knows, and it says so explicitly. This describes the <em>environment</em>,
    /// not an intent: anything a real user could legitimately want must be a command option or a plugin
    /// configuration instead.
    /// </para>
    /// </summary>
    public static bool IsTestRun
    {
        get
        {
            CheckInitialized();
            return _isTestRun;
        }
    }

    /// <summary>
    /// Gets instance name: the <see cref="AppLocalDataPath"/> folder name ("CKli" for a regular run,
    /// "CKli-&lt;instanceName&gt;" otherwise). This is an isolation key and carries no semantics:
    /// use <see cref="IsTestRun"/> to detect a test harness.
    /// </summary>
    public static string InstanceName
    {
        get
        {
            CheckInitialized();
            return _appLocalDataPath.LastPart;
        }
    }

    /// <summary>
    /// Gets the full path of the folder in <see cref="Environment.SpecialFolder.LocalApplicationData"/> to use.
    /// </summary>
    public static NormalizedPath AppLocalDataPath
    {
        get
        {
            CheckInitialized();
            return _appLocalDataPath;
        }
    }

    /// <summary>
    /// Gets the screen to use.
    /// </summary>
    public static IScreen Screen
    {
        get
        {
            CheckInitialized();
            return _screen!;
        }
    }

    /// <summary>
    /// Gets the secrets store to use.
    /// </summary>
    public static ISecretsStore SecretsStore
    {
        get
        {
            CheckInitialized();
            return _secretsStore!;
        }
    }

    /// <summary>
    /// Gets the initial current directory.
    /// </summary>
    public static NormalizedPath CurrentDirectory
    {
        get
        {
            CheckInitialized();
            return _currentDirectory;
        }
    }

    /// <summary>
    /// Gets the current <see cref="StackRepository.StackWorkingFolder"/> if initial <see cref="CurrentDirectory"/> is in a Stack directory.
    /// <see cref="NormalizedPath.IsEmptyPath"/> otherwise.
    /// </summary>
    public static NormalizedPath CurrentStackPath
    {
        get
        {
            CheckInitialized();
            return _currentStackPath;
        }
    }

    /// <summary>
    /// Gets the default CKli environment.
    /// </summary>
    public static CKliEnv DefaultCKliEnv
    {
        get
        {
            CheckInitialized();
            return _defaultCommandContext!;
        }
    }

    /// <summary>
    /// Gets or sets an optional provider for the "Global options:" help display.
    /// This is an awful global but we don't care.
    /// </summary>
    public static Func<ImmutableArray<(ImmutableArray<string> Names, string Description, bool Multiple)>>? GlobalOptions { get; set; }

    /// <summary>
    /// Gets or sets an optional provider for the "Global flags:" help display.
    /// This is an awful global but we don't care.
    /// </summary>
    public static Func<ImmutableArray<(ImmutableArray<string> Names, string Description)>>? GlobalFlags { get; set; }

    /// <summary>
    /// Acquires an exclusive global system lock for this environment: the key is the <see cref="AppLocalDataPath"/>.
    /// </summary>
    /// <param name="monitor">
    /// Monitor to use if available to warn if waiting is required.
    /// When null, a <see cref="Console.WriteLine(string?)"/> is used.
    /// </param>
    /// <returns>A mutex to be disposed once done.</returns>
    public static Mutex AcquireAppMutex( IActivityMonitor? monitor )
    {
        CheckInitialized();
        // On Linux, named mutexes are implemented using named semaphores.
        // Their names cannot contain slashes and must start with a leading slash (or it is implementation-defined).
        // .NET handles the leading slash if it's missing, but it doesn't handle internal slashes.
        // See: https://man7.org/linux/man-pages/man7/sem_overview.7.html
        var mutexName = "Global\\" + _appLocalDataPath.ToString().Replace( Path.DirectorySeparatorChar, '_' ).Replace( ':', '_' );
        var mutex = new Mutex( true, mutexName, out var acquired );
        if( !acquired )
        {
            var msg = $"Waiting for the '{_appLocalDataPath}' mutex to be released.";
            if( monitor != null )
            {
                monitor.UnfilteredLog( LogLevel.Warn | LogLevel.IsFiltered, null, msg, null );
            }
            else
            {
                Console.WriteLine( msg );
            }
            mutex.WaitOne();
        }
        return mutex;
    }

    /// <summary>
    /// Writes the current configuration.
    /// </summary>
    /// <param name="monitor">See <see cref="AcquireAppMutex(IActivityMonitor?)"/>.</param>
    public static void WriteConfiguration( IActivityMonitor? monitor )
    {
        CheckInitialized();
        Throw.DebugAssert( _secretsStore != null );
        using( AcquireAppMutex( monitor ) )
        {
            File.WriteAllText( GetConfigPath(), $"""
                {_secretsStore.GetType().GetWeakAssemblyQualifiedName()}

                """ );
        }
    }

    static NormalizedPath GetConfigPath() => _appLocalDataPath.AppendPart( "config.v0.txt" );

}
