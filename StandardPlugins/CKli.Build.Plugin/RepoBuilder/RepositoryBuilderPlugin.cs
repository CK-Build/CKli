using CK.Core;
using CK.PerfectEvent;
using CKli.ArtifactHandler.Plugin;
using CKli.Core;
using CKli.VersionTag.Plugin;
using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.Build.Plugin;

/// <summary>
/// Abstract factory of cached <see cref="RepoBuilder"/> per <see cref="Repo"/>.
/// Currently always associates a basic <see cref="RepoBuilder"/>.
/// </summary>
public sealed class RepositoryBuilderPlugin : PrimaryRepoPlugin<RepoBuilder>
{
    readonly ArtifactHandlerPlugin _artifactHandler;
    readonly PerfectEventSender<CoreBuildEventArgs> _onCoreBuild;
    readonly ImmutableArray<string> _deleteBeforeBuild;
    // The raw attribute value, null when absent.
    readonly string? _releaseOnWindows;

    // This cache is common to all Repo in all World: this caches the Content Sha of
    // successfully passed tests. All RepoBuilder use it.
    // This is in the $Local (not in the git repository) to allow tests to run on each machine.
    // There is currently no housekeeping.
    internal readonly LocalStringCache _shaTestRunCache;

    /// <summary>
    /// The name of the <see cref="LocalStringCache"/> of the commit contents whose tests have successfully run.
    /// </summary>
    internal const string ShaTestRunCacheName = "TestRun.Sha";

    /// <summary>
    /// Initializes a new builder plugin.
    /// </summary>
    /// <param name="primaryContext">The CKli context.</param>
    /// <param name="artifactHandler">The artifact handler plugin.</param>
    public RepositoryBuilderPlugin( PrimaryPluginContext primaryContext, ArtifactHandlerPlugin artifactHandler )
        : base( primaryContext )
    {
        _artifactHandler = artifactHandler;
        _onCoreBuild = new PerfectEventSender<CoreBuildEventArgs>();
        // Created here (it reads nothing until used): the parallel builds would race on a lazy creation.
        _shaTestRunCache = new LocalStringCache( World.Name, ShaTestRunCacheName );
        World.Events.PluginInfo += PluginInfoRequested;
        World.Events.CreateLTS.Sync += LTSCreated;
        // <Build DeleteBeforeBuild="$StObjGen;*.g.cs" />: entries that a previous build produced and that
        // this one must produce again instead of reusing. CKli knows nothing about a World's code
        // generators, so this is empty by default.
        _deleteBeforeBuild = SplitDeleteBeforeBuild( (string?)primaryContext.Configuration.XElement.Attribute( XNames.DeleteBeforeBuild ) );
        // <Build ReleaseOnWindows="true" />: the raw text is kept. A (bool?) cast throws on a value edited by
        // hand, and a constructor that throws degrades the World to "working without plugins".
        _releaseOnWindows = (string?)primaryContext.Configuration.XElement.Attribute( XNames.ReleaseOnWindows );
    }

    // The "TestRun.Sha" cache records the commit contents whose tests have successfully run: it moves to the new
    // Long Term Support world, the one that keeps the code it has been computed on.
    void LTSCreated( IActivityMonitor monitor, CreateLTSEventArgs e )
    {
        var current = LocalStringCache.GetFilePath( World.Name, ShaTestRunCacheName );
        if( File.Exists( current ) )
        {
            var target = LocalStringCache.GetFilePath( e.LTSWorldName, ShaTestRunCacheName );
            e.AddCreationStep( m => FileHelper.MoveFile( m, current, target ) );
        }
    }

    void PluginInfoRequested( PluginInfoEventArgs e )
    {
        var s = e.ScreenType;
        IRenderable message;
        if( _deleteBeforeBuild.Length > 0 )
        {
            message = s.Text( nameof( XNames.DeleteBeforeBuild ), foreColor: ConsoleColor.Green )
                       .AddRight( s.Text( $"""is "{_deleteBeforeBuild.Concatenate( ";" )}": these git ignored files and folders are deleted from a repository's working folder before it is built.""" )
                                   .Box( marginLeft: 1 ) );
        }
        else
        {
            message = s.Text( nameof( XNames.DeleteBeforeBuild ), foreColor: ConsoleColor.DarkGray )
                       .AddRight( s.Text( """is not set (the default): nothing is deleted before a build. Set it to the git ignored content that a previous build generates (such as "$StObjGen") so that it is produced again instead of being reused.""" )
                                   .Box( marginLeft: 1 ) );
        }
        e.AddMessage( PrimaryPluginContext, message );

        if( _releaseOnWindows == "true" )
        {
            message = s.Text( nameof( XNames.ReleaseOnWindows ), foreColor: ConsoleColor.Green )
                       .AddRight( s.Text( """is true: the Release versions are built on Windows only (stable, "romeo" to "zulu" and exploratory ones). CI versions and "alpha" to "quebec" prereleases are built anywhere.""" )
                                   .Box( marginLeft: 1 ) );
        }
        else if( _releaseOnWindows is not (null or "false") )
        {
            // See CheckReleaseOS.
            message = s.Text( nameof( XNames.ReleaseOnWindows ), foreColor: ConsoleColor.Red )
                       .AddRight( s.Text( $"""is '{_releaseOnWindows}': this is invalid ('true' or 'false' is expected): no version can be built.""" )
                                   .Box( marginLeft: 1 ) );
        }
        else
        {
            message = s.Text( nameof( XNames.ReleaseOnWindows ), foreColor: ConsoleColor.DarkGray )
                       .AddRight( s.Text( """is false (the default): every version is built on any operating system. Set it to true when the World has projects that target Windows: outside Windows they only compile with "EnableWindowsTargeting", and their Release packages must come from a Windows build.""" )
                                   .Box( marginLeft: 1 ) );
        }
        e.AddMessage( PrimaryPluginContext, message );
    }

    /// <inheritdoc />
    protected override Task<bool?> OnPluginSetAsync( IActivityMonitor monitor,
                                                     PluginInfo? pluginInfo,
                                                     string attributeName,
                                                     string? attributeValue )
    {
        bool? result = null;
        if( attributeName.Equals( XNames.DeleteBeforeBuild.LocalName, StringComparison.OrdinalIgnoreCase ) )
        {
            // Refuse an invalid entry rather than persisting a configuration that fails every subsequent build.
            result = CheckEntries( monitor, SplitDeleteBeforeBuild( attributeValue ) )
                     && PrimaryPluginContext.Configuration.SetAttribute( monitor, XNames.DeleteBeforeBuild, attributeValue );
        }
        else if( attributeName.Equals( XNames.ReleaseOnWindows.LocalName, StringComparison.OrdinalIgnoreCase ) )
        {
            result = PrimaryPluginContext.Configuration.SetBooleanAttribute( monitor, XNames.ReleaseOnWindows, attributeValue );
        }
        return Task.FromResult( result );
    }

    /// <summary>
    /// Deletes the files and folders configured by &lt;Build DeleteBeforeBuild="..." /&gt; in the repository's
    /// working folder. They hold content produced by a previous build - possibly by another project of this
    /// very solution - that this build must produce again instead of reusing.
    /// <para>
    /// Entries follow the ".gitignore" rule: an entry without any '/' is matched at any depth (this is what a
    /// per project folder such as "$StObjGen" needs), an entry containing a '/' is anchored at the working
    /// folder. The name part can use the '*' and '?' wildcards.
    /// </para>
    /// <para>
    /// Only git ignored content can be deleted. A build must produce the artifacts of the commit that it tags:
    /// deleting tracked content would build something else, and the hard reset done after the build would
    /// restore the file and hide it. An entry matching non ignored content fails the build.
    /// </para>
    /// <para>
    /// Folders are deleted rather than emptied: they are git ignored, so this is exactly what a fresh clone
    /// looks like (and the hard reset done after the build removes empty folders anyway).
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository that is about to be built.</param>
    /// <returns>True on success, false otherwise.</returns>
    internal bool DeleteBeforeBuild( IActivityMonitor monitor, Repo repo )
    {
        if( _deleteBeforeBuild.Length == 0 ) return true;
        using var _ = monitor.OpenTrace( $"Deleting the content configured by '{XNames.DeleteBeforeBuild}'." );
        // "ckli plugin set" refuses an invalid entry, but the World definition file can be edited by hand.
        if( !CheckEntries( monitor, _deleteBeforeBuild ) ) return false;
        var root = repo.WorkingFolder;
        var git = repo.GitRepository.Repository;
        bool success = true;
        foreach( var e in _deleteBeforeBuild )
        {
            int iSep = e.LastIndexOf( '/' );
            var parent = iSep < 0 ? root : root.Combine( e.Substring( 0, iSep ) );
            var pattern = iSep < 0 ? e : e.Substring( iSep + 1 );
            var depth = iSep < 0 ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            if( !Directory.Exists( parent ) ) continue;
            // EnumerateFileSystemEntries handles both kinds at once: an entry doesn't have to say whether it
            // denotes a file or a folder.
            foreach( var p in Directory.EnumerateFileSystemEntries( parent, pattern, depth ) )
            {
                var relative = new NormalizedPath( p ).RemovePrefix( root );
                if( !git.Ignore.IsPathIgnored( relative ) )
                {
                    monitor.Error( $"""
                        '{XNames.DeleteBeforeBuild}' entry '{e}' matches '{relative}' that is not git ignored.
                        A build must produce the artifacts of the commit that it tags, so only git ignored
                        content can be deleted. Add it to the ".gitignore" file or remove the entry from
                        <Build {XNames.DeleteBeforeBuild}="..." />.
                        """ );
                    success = false;
                    continue;
                }
                monitor.Trace( $"Deleting '{relative}'." );
                if( !(Directory.Exists( p )
                        ? FileHelper.DeleteFolder( monitor, p )
                        : FileHelper.DeleteFile( monitor, p )) )
                {
                    success = false;
                }
            }
        }
        if( !success )
        {
            monitor.Error( $"Unable to delete the content configured by '{XNames.DeleteBeforeBuild}': failing the build." );
        }
        return success;
    }

    /// <summary>
    /// Checks that a version can be produced on this machine: &lt;Build ReleaseOnWindows="true" /&gt; refuses the
    /// versions that are built in Release (see <see cref="CommitBuildInfo.IsReleaseConfiguration(SVersion)"/>)
    /// outside Windows.
    /// <para>
    /// A project that targets Windows compiles elsewhere (with "EnableWindowsTargeting"), but nothing guarantees
    /// the package that such a build produces: the versions that count are built on Windows.
    /// </para>
    /// <para>
    /// This reads a readonly field only: the parallel builds call it concurrently.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository of the version.</param>
    /// <param name="version">The version to produce.</param>
    /// <returns>True when the version can be produced here, false (an error is logged) otherwise.</returns>
    internal bool CheckReleaseOS( IActivityMonitor monitor, Repo repo, SVersion version )
    {
        if( _releaseOnWindows is null or "false" ) return true;
        // "ckli plugin set" refuses an invalid value, but the World definition file can be edited by hand: a
        // typo must not switch the protection off silently.
        if( _releaseOnWindows != "true" )
        {
            monitor.Error( $"""
                Invalid <Build {XNames.ReleaseOnWindows} /> value '{_releaseOnWindows}': 'true' or 'false' is expected.
                Fix it with "ckli plugin set {XNames.ReleaseOnWindows} true" (or "ckli plugin unset {XNames.ReleaseOnWindows}").
                """ );
            return false;
        }
        if( OperatingSystem.IsWindows() || !CommitBuildInfo.IsReleaseConfiguration( version ) ) return true;
        monitor.Error( $"""
            '{repo.DisplayPath}/v{version}' is built in Release: it must be built on Windows (<Build {XNames.ReleaseOnWindows}="true" />).
            """ );
        return false;
    }

    // Splitting cannot fail: the constructor has no monitor, and a typo in the World definition file must not
    // fail the plugin instantiation (that degrades the World to "working without plugins"). Validation is done
    // where a monitor is available: "ckli plugin set" refuses an invalid value, and DeleteBeforeBuild fails the
    // build of a World file that was edited by hand.
    static ImmutableArray<string> SplitDeleteBeforeBuild( string? configuration )
    {
        if( string.IsNullOrWhiteSpace( configuration ) ) return ImmutableArray<string>.Empty;
        var b = ImmutableArray.CreateBuilder<string>();
        foreach( var raw in configuration.Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
        {
            b.Add( new NormalizedPath( raw ).Path );
        }
        return b.DrainToImmutable();
    }

    // An entry must stay inside the working folder: it is a relative path and cannot climb out of it.
    static bool CheckEntries( IActivityMonitor monitor, ImmutableArray<string> entries )
    {
        bool valid = true;
        foreach( var e in entries )
        {
            if( e.StartsWith( '/' ) || new NormalizedPath( e ).Parts.Contains( ".." ) )
            {
                monitor.Error( $"""
                    Invalid '{XNames.DeleteBeforeBuild}' entry '{e}': an entry is relative to the repository's
                    working folder and cannot be rooted nor contain '..'.
                    """ );
                valid = false;
            }
        }
        return valid;
    }

    /// <summary>
    /// Raised right before the build by the <see cref="RepoBuilder"/>.
    /// <para>
    /// The working folder is ready (the "nuget.config" file contains the $"Local/&lt;world name&gt;/NuGet" local feed)
    /// and will be restored after the build.
    /// </para>
    /// </summary>
    public PerfectEvent<CoreBuildEventArgs> OnCoreBuild => _onCoreBuild.PerfectEvent;

    /// <inheritdoc />
    protected override RepoBuilder Create( IActivityMonitor monitor, Repo repo )
    {
        return new RepoBuilder( repo, this, _artifactHandler, _artifactHandler.Get( monitor, repo ) );
    }

    internal async Task<(bool,BuildOutput?)> RaiseOnCoreBuildAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommitBuildInfo buildInfo,
                                                                    string outputPath,
                                                                    bool runTest,
                                                                    CancellationToken cancellation )
    {
        CoreBuildEventArgs? e = null;
        if( _onCoreBuild.HasHandlers )
        {
            using( monitor.OpenInfo( "Raising CoreBuild event." ) )
            {
                bool eventError = false;
                using( monitor.OnError( () => eventError = true ) )
                {
                    e = new CoreBuildEventArgs( monitor, context, buildInfo, outputPath, runTest, cancellation );
                    if( !await _onCoreBuild.SafeRaiseAsync( monitor, e, cancellation ).ConfigureAwait( false )
                        || eventError )
                    {
                        monitor.CloseGroup( $"OnCoreBuild event handling failed." );
                        return (false, null);
                    }
                }
            }
        }
        else
        {
            monitor.Info( $"No listener to the CoreBuild event." );
        }
        return (true, e?.OutputHook);
    }
}
