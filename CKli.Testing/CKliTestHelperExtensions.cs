
using CK.Core;
using CK.Testing;
using CKli.Core;
using LibGit2Sharp;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using static CK.Testing.MonitorTestHelper;

namespace CKli;

/// <summary>
/// Provides extension members to <see cref="IMonitorTestHelper"/> that manage the "Remotes/"
/// and the "Cloned/" folders. 
/// <para>
/// This class has a static initializer that setups the CKli context so it can be used
/// in NUnit context.
/// </para>
/// </summary>
public static partial class CKliTestHelperExtensions
{
    readonly static NormalizedPath _remotesPath;
    readonly static NormalizedPath _barePath;
    readonly static NormalizedPath _clonedPath;
    readonly static WorldName _defaultWorldName;
    readonly static XElement _hostPluginsConfiguration;

    static CKliTestHelperExtensions()
    {
        _remotesPath = TestHelper.TestProjectFolder.AppendPart( "Remotes" );
        _barePath = _remotesPath.AppendPart( "bare" );
        _clonedPath = TestHelper.TestProjectFolder.AppendPart( "Cloned" );

        // Deconstructs PluginMachinery.GetPluginSolutionName( worldName );
        var pluginFolderName = TestHelper.TestProjectFolder.Parts[^3];
        Throw.CheckState( pluginFolderName.Contains( "-Plugins" ) );
        int idx = pluginFolderName.IndexOf( "-Plugins" );
        var stackName = pluginFolderName.Substring( 0, idx );
        string? ltsName = pluginFolderName.Substring( idx + 8 );
        if( ltsName.Length == 0 ) ltsName = null;
        _defaultWorldName = new WorldName( stackName, ltsName );
        Throw.DebugAssert( PluginMachinery.GetPluginSolutionName( _defaultWorldName ) == pluginFolderName );

        var sharedDataFolder = ltsName == null
                                ? TestHelper.SolutionFolder
                                : TestHelper.SolutionFolder.AppendPart( ltsName );

        var localDataFolder = TestHelper.SolutionFolder.AppendPart( "$Local" );
        if( ltsName != null ) localDataFolder = localDataFolder.AppendPart( ltsName );

        // The tests must not depend on the Git settings of the machine (the line endings check of "ckli issue"
        // reads them): the machine levels are a folder that only defines a user (the first commit of an empty
        // repository needs an author).
        var emptyGitConfig = localDataFolder.AppendPart( "TestGitConfig" );
        Directory.CreateDirectory( emptyGitConfig );
        File.WriteAllText( emptyGitConfig.AppendPart( ".gitconfig" ), "[user]\n\tname = CKli Test\n\temail = test@ckli.invalid\n" );
        foreach( var level in (ReadOnlySpan<ConfigurationLevel>)[ConfigurationLevel.Global, ConfigurationLevel.Xdg, ConfigurationLevel.System, ConfigurationLevel.ProgramData] )
        {
            GlobalSettings.SetConfigSearchPaths( level, emptyGitConfig );
        }

        // We must ensure that the CKli.Plugins.CompiledPlugins is available before loading this assembly
        // in the load context because once loaded, we won't be able to "update" it if the compiled plugins
        // weren't available...
        // We may use a ReflectionOnly context or use the Meta API but this costs. We simply consider that
        // if the CKli.CompiledPlugins.cs file is present, then it's fine: we are in a test project that
        // depends on the CKli.Plugins project, so when it is compiled, the CKli.Plugins is also compiled.

        // ReadStackPluginConfiguration checks that no plugins are disabled.
        // If the user deleted the CKli.CompiledPlugins.cs, he must run "ckli plugin compile" to restore the
        // compiled plugins.
        //
        // The default world definition file is at the root of the Stack repository, a LTS world's one is in its
        // "@ltsName/" folder (its shared data folder).
        _hostPluginsConfiguration = ReadStackPluginConfiguration( TestHelper.Monitor,
                                                                  _defaultWorldName,
                                                                  sharedDataFolder.AppendPart( $"{_defaultWorldName.FullName}.xml" ) );

        // We initialize the root environment (no need to wait): any participant can now use the instance name
        // if needed. 
        CKliRootEnv.Initialize( $"{_defaultWorldName.FullName}-Test",
                                screen: new StringScreen(),
                                findCurrentStackPath: false,
                                isTestRun: true );

        var ckliPluginsCompiledFile = sharedDataFolder.AppendPart( pluginFolderName ).AppendPart( "CKli.Plugins" ).AppendPart( "CKli.CompiledPlugins.cs" );
        if( !File.Exists( ckliPluginsCompiledFile ) )
        {
            Throw.InvalidOperationException( $"""
                The compiled plugins source code generated file is missing: '{ckliPluginsCompiledFile}'.
                Please use "ckli plugin compile" to regenerate it. 
                """ );
        }
        var runFolder = localDataFolder.Combine( PluginMachinery.GetLocalRunFolder( pluginFolderName ) );
        var ckliPluginFilePath = runFolder.AppendPart( "CKli.Plugins.dll" );
        if( !File.Exists( ckliPluginFilePath ) )
        {
            Throw.InvalidOperationException( $"The compiled plugins file is missing: '{ckliPluginFilePath}'." );
        }
        var f = GetPluginFactory( ckliPluginFilePath );
        if( f == null )
        {
            Throw.InvalidOperationException( "Unable to get the plugin factory from the compiled plugins." );
        }
        World.DirectPluginFactory = f;

        static XElement ReadStackPluginConfiguration( IActivityMonitor monitor, WorldName worldHostName, NormalizedPath stackDefinitionFile )
        {
            // Reads the host's default world definition definition file <Plugins> element.
            XElement? stackPlugins = null;
            try
            {
                XDocument stackDefinitionDoc = XDocument.Load( stackDefinitionFile, LoadOptions.PreserveWhitespace );
                stackPlugins = stackDefinitionDoc.Root?.Element( "Plugins" );
                if( stackPlugins == null )
                {
                    monitor.Error( "The Stack's World '{worldHostName}' has no <Plugins> element." );
                }
                else if( stackPlugins.Elements().Any( e => (bool?)e.Attribute( "Disabled" ) is true ) )
                {
                    monitor.Error( $"""
                                    The Stack's World '{worldHostName}' <Plugins> element must no have ANY disabled plugins:
                                    {stackPlugins}
                                    """ );
                    stackPlugins = null;
                }
            }
            catch( Exception ex )
            {
                monitor.Error( $"While reading the Stack's World '{worldHostName}' <Plugins> element.", ex );
                stackPlugins = null;
            }
            if( stackPlugins == null )
            {
                Throw.InvalidOperationException( $"Unable to read the Stack's World '{worldHostName}' <Plugins> element." );
            }
            // The branches that the host World has opened (<BranchModel Root="stable"><Explo Name="explo/x" ... /></BranchModel>)
            // are its work state, not a configuration: a test World opens the branches it is about and inherits none of them
            // (an inherited "explo/x" would appear in every branch list of the tests).
            stackPlugins.Elements( "BranchModel" ).Nodes().Remove();
            return stackPlugins;
        }

        static Func<IPluginFactory>? GetPluginFactory( NormalizedPath ckliPluginFilePath )
        {
            var ckliPlugins = Assembly.LoadFrom( ckliPluginFilePath );
            var compiled = ckliPlugins.GetType( "CKli.Plugins.CompiledPlugins" );
            var m = compiled?.GetMethod( "UncheckedGet" );
            return m == null
                    ? null
                    : () => (IPluginFactory)m.Invoke( null, [] )!;
        }

    }

    static Dictionary<string, RemotesFolder>? _remoteRepositories = null;
    static Dictionary<string, RemotesFolder> EnsureRemoteRepositories() => _remoteRepositories ??= InitializeRemotes();

    static Dictionary<string, RemotesFolder> InitializeRemotes()
    {
        var remoteIndexPath = _barePath.AppendPart( "Remotes.txt" );

        var zipPath = _remotesPath.AppendPart( "Remotes.zip" );
        var zipTime = File.GetLastWriteTimeUtc( zipPath );
        if( !File.Exists( remoteIndexPath )
            || File.GetLastWriteTimeUtc( remoteIndexPath ) != zipTime )
        {
            using( TestHelper.Monitor.OpenInfo( $"Last write time of 'Remotes/' differ from 'Remotes/Remotes.zip'. Restoring remotes from zip." ) )
            {
                RestoreRemotesZipAndCreateBareRepositories( remoteIndexPath, zipPath, zipTime );
            }
        }
        return File.ReadAllLines( remoteIndexPath )
                    .Select( l => l.Split( '/' ) )
                    .GroupBy( names => names[0], names => names[1] )
                    .Select( g => new RemotesFolder( _barePath.AppendPart( g.Key ), null ) )
                    .ToDictionary( r => r.FullName );

        static void RestoreRemotesZipAndCreateBareRepositories( NormalizedPath remoteIndexPath, NormalizedPath zipPath, DateTime zipTime )
        {
            // Cleanup "bare/" content if it exists and delete any existing unzipped repositories.
            foreach( var stack in Directory.EnumerateDirectories( _remotesPath ) )
            {
                var stackName = Path.GetFileName( stack.AsSpan() );
                if( stackName.Equals( "bare", StringComparison.OrdinalIgnoreCase ) )
                {
                    foreach( var openedBare in Directory.EnumerateDirectories( stack ) )
                    {
                        FileHelper.DeleteFolder( TestHelper.Monitor, openedBare ).ShouldBeTrue();
                    }
                    foreach( var zippedBareOrRemotesIndex in Directory.EnumerateFiles( stack ) )
                    {
                        Throw.Assert( Path.GetFileName( zippedBareOrRemotesIndex ) == "Remotes.txt"
                                        || zippedBareOrRemotesIndex.EndsWith( ".zip" ) );
                        FileHelper.DeleteFile( TestHelper.Monitor, zippedBareOrRemotesIndex ).ShouldBeTrue();
                    }
                }
                else
                {
                    foreach( var repository in Directory.EnumerateDirectories( stack ) )
                    {
                        if( !FileHelper.DeleteClonedFolderOnly( TestHelper.Monitor, repository, out var _ ) )
                        {
                            TestHelper.Monitor.Warn( $"Folder '{repository}' didn't contain a .git folder. All folders in Remotes/<stack> should be git working folders." );
                        }
                    }
                }
            }

            // Extracts Remotes.zip content.
            // Disallow overwriting: .gitignore file and README.md must not be in the Zip archive.
            ZipFile.ExtractToDirectory( zipPath, _remotesPath, overwriteFiles: false );
            // Fills the bare/ with the .zip of the bare repositories and creates the Remotes.txt
            // index file.
            var remotesIndex = new StringBuilder();
            Directory.CreateDirectory( _barePath );
            foreach( var stack in Directory.EnumerateDirectories( _remotesPath ) )
            {
                var stackName = Path.GetFileName( stack.AsSpan() );
                if( !stackName.Equals( "bare", StringComparison.OrdinalIgnoreCase ) )
                {
                    var bareStack = Path.Combine( _barePath, new string( stackName ) );
                    foreach( var repository in Directory.EnumerateDirectories( stack ) )
                    {
                        var src = new DirectoryInfo( Path.Combine( repository, ".git" ) );
                        var dst = Path.Combine( bareStack, Path.GetFileName( repository ), ".git" );
                        var target = new DirectoryInfo( dst );
                        FileUtil.CopyDirectory( src, target );
                        using var r = new Repository( dst );
                        r.Config.Set( "core.bare", true );
                        remotesIndex.AppendLine( $"{stackName}/{Path.GetFileName( repository )}" );
                    }
                    ZipFile.CreateFromDirectory( bareStack, bareStack + ".zip" );
                }
            }
            File.WriteAllText( remoteIndexPath, remotesIndex.ToString() );
            File.SetLastWriteTimeUtc( remoteIndexPath, zipTime );
        }
    }


    extension( IMonitorTestHelper helper )
    {
        /// <summary>
        /// Gets the "Remotes/" path in the test project folder where
        /// remote repositories are defined and managed.
        /// </summary>
        public NormalizedPath CKliRemotesPath => _remotesPath;

        /// <summary>
        /// Gets the "Cloned/" path in the test project folder where
        /// remote repositories are cloned and used by tests (see <see cref="RemotesFolder.CloneAsync(NormalizedPath, bool, Action{IActivityMonitor, NormalizedPath, XElement}?, bool)"/>).
        /// </summary>
        public NormalizedPath CKliClonedPath => _clonedPath;

        /// <summary>
        /// Gets the default World name that contains the plugins (and these tests).
        /// </summary>
        public WorldName CKliDefaultWorldName => _defaultWorldName;

        /// <summary>
        /// Gets the <see cref="StackRepository.StackWorkingFolder"/> (the ".PrivateStack" or ".PublicStack" folder)
        /// of the host stack.
        /// </summary>
        public NormalizedPath CKliStackWorkingFolder => helper.SolutionFolder;
    }

    /// <summary>
    /// When a test pushes (from git local to remotes), we need the PAT
    /// for the "FILESYSTEM".
    /// <para>
    /// That is useless (credentials are not used on local file system) but it's
    /// good to not make an exception for this case: <see cref="RemoveFileSystemWritePAT(IMonitorTestHelper)"/> should be used
    /// to restore the no-push default.
    /// </para> 
    /// </summary>
    /// <param name="helper">This helper.</param>
    public static void SetFileSystemWritePAT( this IMonitorTestHelper helper )
    {
        ProcessRunner.RunProcess( helper.Monitor,
                                  "dotnet",
                                  $"""user-secrets set FILESYSTEM_GIT "don't care" --id {CKliRootEnv.InstanceName}""",
                                  Environment.CurrentDirectory )
                     .ShouldBe( 0 );
    }

    /// <summary>
    /// When a test DOESN'T push (it has no impact on the remotes), we remove
    /// the secret: this ensures that the test doesn't push anything.
    /// </summary>
    /// <param name="helper">This helper.</param>
    public static void RemoveFileSystemWritePAT( this IMonitorTestHelper helper )
    {
        ProcessRunner.RunProcess( helper.Monitor,
                                  "dotnet",
                                  $"""user-secrets remove FILESYSTEM_GIT --id {CKliRootEnv.InstanceName}""",
                                  Environment.CurrentDirectory )
                     .ShouldBe( 0 );
    }

    /// <summary>
    /// Must be called by tests to cleanup their respective "Cloned/&lt;test-name&gt;" where they can clone
    /// the stacks they want from the "Remotes" thanks to <see cref="RemotesFolder.CloneAsync(ClonedFolder, Action{IActivityMonitor, NormalizedPath, XElement}?, bool)"/>.
    /// </summary>
    /// <param name="helper">This helper.</param>
    /// <param name="methodTestName">The test name.</param>
    /// <param name="clearStackRegistryFile">True to clear the stack registry (<see cref="StackRepository.ClearRegistry"/>).</param>
    /// <returns>The <see cref="ClonedFolder"/> with the path to the cleaned folder.</returns>
    public static ClonedFolder InitializeClonedFolder( this IMonitorTestHelper helper,
                                                       [CallerMemberName] string? methodTestName = null,
                                                       bool clearStackRegistryFile = true )
    {
        NormalizedPath path = PrepareWorkingTestFolder( helper, methodTestName, clearStackRegistryFile );
        return new ClonedFolder( path );
    }

    /// <summary>
    /// Cleanup the "Cloned/&lt;test-name&gt;" folder and clears the stack registry (<see cref="StackRepository.ClearRegistry"/>).
    /// </summary>
    /// <param name="helper">This helper.</param>
    /// <param name="methodTestName">The test name.</param>
    /// <param name="clearStackRegistryFile">True to clear the stack registry (<see cref="StackRepository.ClearRegistry"/>).</param>
    /// <returns>The path to the cleaned folder.</returns>
    public static NormalizedPath PrepareWorkingTestFolder( this IMonitorTestHelper helper,
                                                           [CallerMemberName] string? methodTestName = null,
                                                           bool clearStackRegistryFile = true )
    {
        var path = _clonedPath.AppendPart( methodTestName );
        if( Directory.Exists( path ) )
        {
            RemoveAllReadOnlyAttribute( path );
            helper.CleanupFolder( path, ensureFolderAvailable: true );
        }
        else
        {
            Directory.CreateDirectory( path );
        }
        if( clearStackRegistryFile )
        {
            Throw.CheckState( StackRepository.ClearRegistry( TestHelper.Monitor ) );
        }

        return path;

        static void RemoveAllReadOnlyAttribute( string folder )
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = false,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.System
            };
            foreach( var f in Directory.EnumerateFiles( folder, "*", options ) )
            {
                File.SetAttributes( f, FileAttributes.Normal );
            }
        }

    }

    /// <summary>
    /// Obtains a clean (unmodified) <see cref="RemotesFolder"/> that must exist.
    /// </summary>
    /// <param name="helper">This helper.</param>
    /// <param name="fullName">The <see cref="RemotesFolder.FullName"/> to use.</param>
    /// <returns>The remotes collection.</returns>
    public static RemotesFolder OpenRemotes( this IMonitorTestHelper helper, string fullName )
    {
        var r = EnsureRemoteRepositories()[fullName];
        // Deletes the current repository that may have been modified
        // and extracts a brand new bare git repository.
        var path = _barePath.AppendPart( r.FullName );
        FileHelper.DeleteFolder( TestHelper.Monitor, path ).ShouldBeTrue();
        ZipFile.ExtractToDirectory( path + ".zip", path, overwriteFiles: false );
        return r;
    }

    /// <summary>
    /// Creates, deletes or updates a "CKliTouchAndCommit.txt" file (by default) in the <paramref name="folder"/> and
    /// creates a new commit on a specified branch or on the currently checked out branch.
    /// <para>
    /// The branch must exist: this method doesn't create a branch and this is intended (where should the branch start?).
    /// </para>
    /// <para>
    /// By default, the commit uses the Author and Committer signature "CKli.Testing", "none", <see cref="DateTimeOffset.Now"/>.
    /// </para>
    /// </summary>
    /// <param name="helper">This helper.</param>
    /// <param name="folder">The absolute folder (must be in a Git working folder).</param>
    /// <param name="branchName">The branch name to update (or null to touch the working folder and commit on the current repository head).</param>
    /// <param name="commitMessage">Optional commit message. Defaults to "Touching '&lt;relative file path&gt;'.".</param>
    /// <param name="fileContent">
    /// Content provider.
    /// When returning null, the file is deleted.
    /// Defaults to the current content with a new line and the <see cref="Environment.TickCount64"/>.
    /// </param>
    /// <param name="fileName">File name to create or alter in the <paramref name="folder"/>.</param>
    /// <param name="committer">Defaults to signature "CKli.Testing", "none", <see cref="DateTimeOffset.Now"/>.</param>
    public static void TouchAndCommit( this IMonitorTestHelper helper,
                                       NormalizedPath folder,
                                       string? branchName,
                                       string? commitMessage = null,
                                       Func<string?,string?>? fileContent = null,
                                       string fileName = "CKliTouchAndCommit.txt",
                                       Signature? committer = null )
    {
        NormalizedPath gitPath = Repository.Discover( folder );
        if( gitPath.IsEmptyPath )
        {
            if( !Directory.Exists( folder ) )
            {
                Throw.ArgumentException( nameof( folder ), $"Path '{folder}' doesn't exist." );
            }
            Throw.ArgumentException( nameof( folder ), $"Unable to find the .git folder from '{folder}'." );
        }
        gitPath = gitPath.RemoveLastPart();
        using( var git = new Repository( gitPath ) )
        {
            gitPath.TryGetRelativePathTo( folder, out var relativeGitPath ).ShouldBeTrue();
            var filePath = relativeGitPath.AppendPart( fileName );

            TouchAndCommit( helper, git, filePath, branchName, commitMessage, fileContent, committer );
        }
    }

    /// <summary>
    /// Creates, deletes or updates a file in a <see cref="Repository"/>'s branch. Automatically uses the working folder if the
    /// branch is checked out and creates the directories if needed.
    /// <para>
    /// The branch must exist: this method doesn't create a branch and this is intended (where should the branch start?).
    /// </para>
    /// <para>
    /// By default, the commit uses the Author and Committer signature "CKli.Testing", "none", <see cref="DateTimeOffset.Now"/>.
    /// </para>
    /// </summary>
    /// <param name="helper">This helper.</param>
    /// <param name="git">The Repository.</param>
    /// <param name="filePath">The path to the file in the repository. Can be absolute (in the repository) or relative.</param>
    /// <param name="branchName">The branch name to update (or null to touch the working folder and commit on the current repository head).</param>
    /// <param name="commitMessage">Optional commit message. Defaults to "Touching '{<paramref name="filePath"/>}'.".</param>
    /// <param name="fileContent">
    /// Content provider.
    /// When returning null, the file is deleted.
    /// Defaults to the current content with a new line and the <see cref="Environment.TickCount64"/>.
    /// </param>
    /// <param name="committer">Defaults to signature "CKli.Testing", "none", <see cref="DateTimeOffset.Now"/>.</param>
    public static void TouchAndCommit( this IMonitorTestHelper helper,
                                       Repository git,
                                       NormalizedPath filePath,
                                       string? branchName = null,
                                       string? commitMessage = null,
                                       Func<string?, string?>? fileContent = null,
                                       Signature? committer = null )
    {
        committer ??= new Signature( "CKli.Testing", "none", DateTimeOffset.Now );

        NormalizedPath workingFolder = git.Info.WorkingDirectory;
        Throw.CheckState( "The repository cannot be a bare one.", !workingFolder.IsEmptyPath );

        // Normalize filePath to the relative path in the working folder.
        NormalizedPath absoluteFilePath;
        if( filePath.StartsWith( workingFolder ) )
        {
            absoluteFilePath = filePath;
            filePath = filePath.RemoveFirstPart( workingFolder.Parts.Count );
        }
        else
        {
            if( filePath.IsRooted )
            {
                Throw.ArgumentException( nameof(filePath), $"Path '{filePath}' must be in '{workingFolder}'." );
            }
            absoluteFilePath = workingFolder.Combine( filePath );
        }

        if( string.IsNullOrEmpty( commitMessage ) )
        {
            commitMessage = $"Touching '{filePath}'.";
        }

        fileContent ??= s => s == null ? Environment.TickCount64.ToString() : $"{s}{Environment.NewLine}{Environment.TickCount64}";

        if( branchName != null )
        {
            var b = git.Branches[branchName];
            if( b == null )
            {
                Throw.ArgumentException( $"Unable to find branch '{branchName}'." );
            }

            if( !b.IsCurrentRepositoryHead )
            {
                TreeDefinition tDef = TreeDefinition.From( b.Tip.Tree );
                string? content = null;
                TreeEntryDefinition? fileDef = tDef[filePath];
                if( fileDef != null )
                {
                    if( fileDef.TargetType != TreeEntryTargetType.Blob || fileDef.Mode != Mode.NonExecutableFile )
                    {
                        Throw.InvalidOperationException( $"Entry '{filePath}' in branch '{branchName}' must be a non executable Blob." );
                    }
                    content = git.Lookup<Blob>( fileDef.TargetId ).GetContentText();
                }

                var newContent = fileContent( content );

                if( newContent != null )
                {
                    ObjectId textId = git.ObjectDatabase.Write<Blob>( Encoding.UTF8.GetBytes( newContent ) );
                    tDef.Add( filePath, textId, Mode.NonExecutableFile );
                }
                else
                {
                    tDef.Remove( filePath );
                }
                var newTree = git.ObjectDatabase.CreateTree( tDef );
                var newCommit = git.ObjectDatabase.CreateCommit( committer, committer, commitMessage, newTree, [b.Tip], prettifyMessage: true );
                git.Refs.UpdateTarget( b.Reference, newCommit.Id, null );
                return;
            }
        }
        // Either the branchName is null (the user wants to work in the head) or the
        // branch is the one currently checked out: use the working folder.

        var fContent = File.Exists( absoluteFilePath )
                           ? File.ReadAllText( absoluteFilePath )
                           : null;
        var newFContent = fileContent( fContent );
        if( newFContent != null )
        {
            Directory.CreateDirectory( absoluteFilePath.RemoveLastPart() );
            File.WriteAllText( absoluteFilePath, newFContent );
        }
        else
        {
            if( fContent != null )
            {
                FileHelper.DeleteFile( helper.Monitor, absoluteFilePath );
            }
        }
        Commands.Stage( git, "*" );
        git.Commit( commitMessage, committer, committer );
    }

    /// <summary>
    /// Uses a "Cloned/" folder (that has been handled by another test) to create a new "Remote/" one.
    /// <list type="bullet">
    ///     <item>The source "Cloned/builderMethodName" must exist and must obviously be the result of a successful unit test.</item>
    ///     <item>The target "Remote/stack(testState)" must not already exist.</item>
    ///     <item>This removes the "origin" remote from all the repositories</item>
    ///     <item>The source "Cloned/builderMethodName" is cleared once done.</item>
    ///     <item>The "Remotes/Remotes.zip" must be updated thanks to the "ZipRemotes.ps1" script.</item>
    /// </list>
    /// </summary>
    /// <param name="helper">This helper.</param>
    /// <param name="builderMethodName">The name of the method that worked on the "Cloned/&lt;builderMethodName&gt;" to setup it. Example: "CKt_init_Async".</param>
    /// <param name="stackName">The stack name to consider. Example: "CKt".</param>
    /// <param name="testStateName">
    /// The state name for the new Remote. Example: "(initialized)" will create "CKt(initialized)" remote folder.
    /// Parentheses are required.
    /// </param>
    public static void CKliCreateRemoteFolderFromCloned( this IMonitorTestHelper helper, string builderMethodName, string stackName, string testStateName )
    {
        Throw.CheckArgument( !string.IsNullOrEmpty( testStateName ) && testStateName[0] == '(' && testStateName[^1] == ')' );
        var destination = TestHelper.CKliRemotesPath.AppendPart( stackName + testStateName );
        if( Directory.Exists( destination ) )
        {
            Throw.CKException( $"""
                Target directory already exists: '{destination}'.
                It must be explicitly deleted before calling this method:

                FileHelper.DeleteFolder( TestHelper.Monitor, TestHelper.CKliRemotesPath.AppendPart( "{stackName + testStateName}" ) );

                """ );
        }
        var source = TestHelper.CKliClonedPath.AppendPart( builderMethodName ).AppendPart( stackName );
        var context = new CKliEnv( source );
        if( !StackRepository.OpenWorldFromPath( TestHelper.Monitor, context, out var stack, out var world, skipPullStack: true, withPlugins: false ) )
        {
            Throw.CKException( $"Unable to open cloned stack '{stackName}' from '{context.CurrentDirectory}'." );
        }

        var copyRoadmap = new List<(NormalizedPath, string)>() { (stack.StackWorkingFolder, stack.StackName + "-Stack") };
        try
        {
            var allRepos = world.GetAllDefinedRepo( TestHelper.Monitor );
            if( allRepos == null )
            {
                Throw.CKException( $"Unable to enumerate Repos in '{world.Name}'." );
            }
            foreach( var repo in allRepos )
            {
                if( !repo.GitRepository.CheckCleanCommit( TestHelper.Monitor ) )
                {
                    Throw.CKException( $"Repository '{repo.DisplayPath}' is dirty." );
                }
                repo.GitRepository.Repository.Network.Remotes.Remove( "origin" );
                copyRoadmap.Add( (repo.WorkingFolder, repo.WorkingFolder.LastPart) );
            }
            stack.GitRepository.Repository.Network.Remotes.Remove( "origin" );
        }
        finally
        {
            stack.Dispose();
        }

        foreach( var (path, name) in copyRoadmap )
        {
            var target = destination.AppendPart( name );
            Directory.CreateDirectory( target );
            FileUtil.CopyDirectory( new DirectoryInfo( path ), new DirectoryInfo( target ) );
        }
        TestHelper.InitializeClonedFolder( builderMethodName, clearStackRegistryFile: true );
    }

}


