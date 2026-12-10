using CK.Core;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CKli.Core;

sealed partial class World
{
    /// <summary>
    /// Name of the work-in-progress folder at the root of a world that CKli fully ignores.
    /// It can be a plain folder or a git repository (with or without an origin) and can contain
    /// any number of repositories: none of them is part of the world's physical layout.
    /// </summary>
    public const string WipFolderName = ".wip";

    /// <summary>
    /// Captures the <c>&lt;Repository Url="..." /&gt;</c> element.
    /// </summary>
    /// <param name="Url">The repository url.</param>
    /// <param name="XElement">
    /// The source configuration element from the definition file.
    /// <para>
    /// A <see cref="InvalidOperationException"/> is thrown by any modification to this element.
    /// </para>
    /// </param>
    /// <param name="Path">The repository path (computed from the <c>&lt;Folder ... &gt;</c> elements).</param>
    public readonly record struct RepoLayout( Uri Url, XElement XElement, NormalizedPath Path );

    /// <summary>
    /// Gets whether <see cref="AddRepositoryAsync"/>, <see cref="RemoveRepository"/> or <see cref="XifLayout"/> can be called.
    /// </summary>
    public bool CanChangeLayout => _firstRepo == null;

    /// <summary>
    /// Adds a new repository.
    /// <para>
    /// This can be called only if <see cref="CanChangeLayout"/> is true otherwise an <see cref="InvalidOperationException"/> is thrown.
    /// </para>
    /// <list type="number">
    ///     <item>The uri must be valid (see <see cref="GitRepositoryKey.GetRepositoryUrlError(Uri)"/>) and must not be a "-Stack" repository.</item>
    ///     <item>No existing repository must exist with the same repository name.</item>
    ///     <item>The path must be <see cref="LocalWorldName.WorldRoot"/> or starts with it (it should not end with the repository name).</item>
    ///     <item>The path must not be below any existing repository.</item>
    ///     <item>The repository is cloned.</item>
    ///     <item>The world definition file is updated, saved and committed in the Stack repository.</item>
    /// </list>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The CKli minimal context. The CurrentDirectory is the folder of the new repo.</param>
    /// <param name="gitKey">The repository key.</param>
    /// <param name="initialBranchName">
    /// The branch of the initial commit when the remote repository is empty (see <see cref="RepoAddingEventArgs.DefaultBranchName"/>).
    /// Defaults to the "init.defaultBranch" of the git configuration.
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public async Task<bool> AddRepositoryAsync( IActivityMonitor monitor, CKliEnv context, GitRepositoryKey gitKey, string? initialBranchName = null )
    {
        Throw.CheckState( CanChangeLayout );
        Throw.CheckArgument( !gitKey.IsStackRepository );

        NormalizedPath folderPath = context.CurrentDirectory;
        using var _ = monitor.OpenInfo( $"Adding '{gitKey.RepositoryName}' ({gitKey.OriginUrl}) to world '{_name.FullName}'." );
        // Check the folder path.
        if( !folderPath.StartsWith( _name.WorldRoot, strict: false ) )
        {
            monitor.Error( $"Invalid folder path '{folderPath}'. It must be '{_name.WorldRoot}' or below (in a sub folder)." );
            return false;
        }
        // And normalize it: it now ends with the repository name from the Uri.
        // This supports the scenario where the user pre-created the "MyRepo" folder: instead of
        // having "MyRepo/MyRepo", we kindly remote the leaf.
        // But we avoid to do this on the world root (so we support a XXX repository in a XXX-Stack).
        NormalizedPath subFolderPath;
        if( folderPath.LastPart.Equals( gitKey.RepositoryName, StringComparison.OrdinalIgnoreCase ) && folderPath != _name.WorldRoot )
        {
            // Normalize case and obtains the sub folder path.
            subFolderPath = folderPath.RemoveLastPart();
            folderPath = subFolderPath.AppendPart( gitKey.RepositoryName );
            monitor.Warn( $"Useless '{gitKey.RepositoryName}' specified in last folder of '{folderPath}'." );
        }
        else
        {
            subFolderPath = folderPath;
            folderPath = folderPath.AppendPart( gitKey.RepositoryName );
        }
        // Each path part must be a valid folder name.
        foreach( var f in subFolderPath.Parts.Skip( _name.WorldRoot.Parts.Count ) )
        {
            if( !WorldDefinitionFile.IsValidFolderName( f ) )
            {
                monitor.Error( $"""
                    Invalid folder path '{folderPath}'.
                    Folder '{f}' is not a valid folder name.
                    """ );
                return false;
            }
        }

        // The folder path must not be in an existing repository.
        foreach( var (uri, _, path) in _layout )
        {
            if( path.StartsWith( folderPath, strict: false ) )
            {
                monitor.Error( $"""
                    Invalid folder path '{folderPath}'.
                    Cannot add a repository inside an other one: repository '{uri}' is cloned at '{path}'.
                    """ );
                return false;
            }
            if( path.LastPart.Equals( gitKey.RepositoryName, StringComparison.OrdinalIgnoreCase ) )
            {
                monitor.Error( $"""
                    Cannot add repository '{gitKey.OriginUrl}'.
                    A repository with the same name exists: '{uri}' cloned at '{path}'.
                    """ );
                return false;
            }
        }

        // Before updating the definition file, we must ensure that there is no existing "alien" folder...
        if( Directory.Exists( folderPath ) )
        {
            monitor.Error( $"""
                    Unable to add repository at '{folderPath}'.
                    The folder already exists.
                    """ );
            return false;
        }

        XElement xRepo = _definitionFile.CreateDefaultRepositoryElement( monitor, gitKey.OriginUrl );
        // ...and we must ensure that it can be cloned.
        using( var gitRepository = GitRepository.Clone( monitor, gitKey, _stackRepository.Context.Committer, folderPath, folderPath, _scopeAlive, initialBranchName ) )
        {
            if( gitRepository == null ) return false;
            // The working folder is successfully cloned.
            // We raise the RepoAdded event here: the plugins can play with the GitRepository.
            if( _events._repoAddedEventSender.HasHandlers )
            {
                if( !await _events._repoAddedEventSender.SafeRaiseAsync( monitor, new RepoAddedEventArgs( monitor, _stackRepository.Context, this, gitRepository, xRepo ) ).ConfigureAwait( false ) )
                {
                    return false;
                }
            }
            // We can dispose the Repository and update the definition file.
        }
        if( !_name.Stack.Commit( monitor, $"Before adding repository '{folderPath.LastPart}' ({gitKey.OriginUrl}) in world {_name.FullName}." )
            || !_definitionFile.AddRepository( monitor, subFolderPath.Parts.Skip( _name.WorldRoot.Parts.Count ), gitKey.OriginUrl, xRepo ) )
        {
            return false;
        }
        if( _name.Stack.Commit( monitor, $"Added repository '{folderPath.LastPart}'." ) )
        {
            _cachedRepositories.Clear();
            _ckliRepoIndex.Clear();
            FillCachedRepositories();
            // Finalize: "ckli issue --fix" (with display of the issues).
            // We need the repository for the event.
            var newOne = GetDefinedRepo( monitor, gitKey.OriginUrl.ToString() );
            if( newOne == null )
            {
                return false;
            }
            var issues = new List<Issue>();
            return _events.SafeRaiseEvent( monitor, new IssueEventArgs( monitor, context, this, [newOne], issues ) )
                   && await HandleIssuesAsync( monitor, context, issues, displayIssues: true, applyAutoFixes: true, _scopeAlive ).ConfigureAwait( false );
        }
        return false;
    }

    /// <summary>
    /// Finds a repository of this <see cref="Layout"/> by its name (the last part of its path) or its url
    /// (case insensitive). This doesn't load any <see cref="Repo"/>.
    /// </summary>
    /// <param name="nameOrUrl">The repository name or url.</param>
    /// <param name="layout">The found layout.</param>
    /// <returns>True if found, false otherwise.</returns>
    public bool TryFindLayout( string nameOrUrl, out RepoLayout layout )
    {
        foreach( var l in _layout )
        {
            if( l.Path.LastPart.Equals( nameOrUrl, StringComparison.OrdinalIgnoreCase )
                || nameOrUrl.Equals( l.Url.ToString(), StringComparison.OrdinalIgnoreCase ) )
            {
                layout = l;
                return true;
            }
        }
        layout = default;
        return false;
    }

    /// <summary>
    /// Removes a repository: its working folder is deleted and it is removed from the definition file.
    /// <para>
    /// The working folder is first moved out of the World (in the git ignored <see cref="LocalWorldName.LocalDataFolder"/>):
    /// when it can't be moved (typically because a process holds one of its files), nothing is changed. Once the definition
    /// file is updated, the moved folder is deleted: a failure there is only a warning (it is deleted by the next removal).
    /// </para>
    /// <para>
    /// This can be called only if <see cref="CanChangeLayout"/> is true otherwise an <see cref="InvalidOperationException"/> is thrown.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="nameOrUrl">The repository name or url.</param>
    /// <returns>True on success, false on error.</returns>
    public bool RemoveRepository( IActivityMonitor monitor, string nameOrUrl )
    {
        Throw.CheckState( CanChangeLayout );
        if( TryFindLayout( nameOrUrl, out var found ) )
        {
            var (url, _, path) = found;
            if( !_name.Stack.Commit( monitor, $"Before removing repository '{nameOrUrl}' from world '{_name.FullName}'." ) )
            {
                return false;
            }
            var removedFolder = _name.LocalDataFolder.AppendPart( RemovedRepositoriesFolderName );
            var removedPath = removedFolder.AppendPart( path.LastPart );
            using( monitor.OpenInfo( $"Removing '{path.LastPart}' ({url}) from world '{_name.FullName}'." ) )
            {
                // A previous removal may have left its folder there.
                if( !FileHelper.DeleteFolder( monitor, removedPath ) )
                {
                    monitor.Error( $"Unable to delete '{removedPath}' (a previous removal of '{path.LastPart}'): nothing has been changed." );
                    return false;
                }
                bool moved = false;
                if( Directory.Exists( path ) )
                {
                    if( !FileHelper.MoveFolder( monitor, path, removedPath ) )
                    {
                        monitor.Error( $"""
                            Unable to move the folder of '{path.LastPart}' out of the World: nothing has been changed.
                            A process may hold one of its files (a 'dotnet' build server: 'dotnet build-server shutdown').
                            """ );
                        return false;
                    }
                    moved = true;
                }
                if( !_definitionFile.RemoveRepository( monitor, url, removeEmptyFolder: true ) )
                {
                    if( moved && !FileHelper.MoveFolder( monitor, removedPath, path ) )
                    {
                        monitor.Error( $"The folder of '{path.LastPart}' is now '{removedPath}': move it back." );
                    }
                    return false;
                }
            }
            if( !_name.Stack.Commit( monitor, $"Removed repository '{path.LastPart}' ({url})." ) )
            {
                return false;
            }
            _cachedRepositories.Clear();
            _ckliRepoIndex.Clear();
            FillCachedRepositories();
            if( !FileHelper.DeleteFolder( monitor, removedPath ) )
            {
                monitor.Warn( $"Repository '{path.LastPart}' has been removed but its folder '{removedPath}' couldn't be deleted: delete it." );
            }
            return true;
        }
        // Removing is idempotent: this is not a warning.
        monitor.Info( ScreenType.ScreenTag, $"Repository '{nameOrUrl}' is not defined in world '{_name.FullName}': nothing to remove." );
        return true;
    }

    /// <summary>
    /// The sub folder of the <see cref="LocalWorldName.LocalDataFolder"/> where <see cref="RemoveRepository"/> moves
    /// the folder of a repository before deleting it.
    /// </summary>
    const string RemovedRepositoriesFolderName = "RemovedRepositories";

    /// <summary>
    /// Tries to fix the physical layout of the world. This doesn't change this world's <see cref="Layout"/>.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="deleteAliens">True to delete repositories that are not defined in this world.</param>
    /// <param name="newClones">Outputs the Repo that have been cloned.</param>
    /// <returns>True on success, false on error.</returns>
    public bool FixLayout( IActivityMonitor monitor, bool deleteAliens, out List<Repo>? newClones )
    {
        newClones = null;
        var actions = CreateFixOrXifLayoutRoadMap( monitor, fix: true );
        if( actions == null ) return false;
        if( actions.Count == 0 ) return true;

        var message = $"""
            Updating '{_name.FullName}' folders with:
            {string.Join( Environment.NewLine, actions.Where( a => a is not Suppress).Select( a => a.ToString( _name.WorldRoot.Parts.Count ) ) )}
            """;
        using var _ = monitor.OpenInfo( message );

        var potentiallyEmptyFolders = new HashSet<NormalizedPath>();

        if( !ExecuteMoves( monitor, this, actions, potentiallyEmptyFolders, _scopeAlive ) )
        {
            monitor.Error( "Error while fixing layout. This must be manually fixed." );
            return false;
        }
        if( !ExecuteClones( monitor, this, _stackRepository.Context.Committer, actions, out newClones, _scopeAlive ) )
        {
            return false;
        }
        ExecuteSuppress( monitor, this, deleteAliens, actions, potentiallyEmptyFolders, _scopeAlive );
        if( _scopeAlive.IsCancellationRequested )
        {
            return false;
        }

        potentiallyEmptyFolders.Remove( _name.WorldRoot );
        if( potentiallyEmptyFolders.Count > 0 )
        {
            DeletePotentiallyEmptyFolders( monitor, potentiallyEmptyFolders );
        }
        return _events.SafeRaiseEvent( monitor, new FixedAllLayoutEventArgs( monitor, _stackRepository.Context, this, newClones ) );

        static bool ExecuteMoves( IActivityMonitor monitor,
                                  World world,
                                  List<LayoutAction> actions,
                                  HashSet<NormalizedPath> potentiallyEmptyFolders,
                                  CancellationToken cancellation )
        {
            bool success = true;
            foreach( var m in actions.OfType<Move>() )
            {
                if( cancellation.IsCancellationRequested ) break;
                success &= FileHelper.MoveFolder( monitor, m.Path, m.NewPath, potentiallyEmptyFolders );
            }
            return success;
        }

        static bool ExecuteClones( IActivityMonitor monitor,
                                   World world,
                                   Signature committer,
                                   List<LayoutAction> actions,
                                   [NotNullWhen( true )] out List<Repo>? newClones,
                                   CancellationToken cancellation )
        {
            bool success = true;
            newClones = null;
            // No parallelism here because we interact with world._cachedRepositories.
            // Not a big issue because in practice there's a few repositories to fix.
            foreach( var c in actions.OfType<Clone>() )
            {
                Throw.DebugAssert( "Since we must Clone, the cached repository is missing.", world._cachedRepositories[c.Uri.ToString()] == null );
                Throw.DebugAssert( "Since we must Clone, the cached repository is missing.", world._cachedRepositories[c.Path] == null );
                if( cancellation.IsCancellationRequested )
                {
                    return false;
                }
                var gitKey = new GitRepositoryKey( world._stackRepository.SecretsStore, c.Uri, world._stackRepository.IsPublic );
                var cloned = GitRepository.Clone( monitor,
                                                  gitKey,
                                                  committer,
                                                  c.Path,
                                                  c.Path.RemoveFirstPart( world.Name.WorldRoot.Parts.Count ),
                                                  cancellation );
                if( cloned == null )
                {
                    success = false;
                }
                else
                {
                    var repo = world.CreateRepo( monitor, world.Layout.IndexOf( e => e.Path == c.Path ), cloned );
                    newClones ??= new List<Repo>();
                    newClones.Add( repo );
                }
            }
            return success;
        }

        static void ExecuteSuppress( IActivityMonitor monitor,
                                     World world,
                                     bool deleteAliens,
                                     List<LayoutAction> actions,
                                     HashSet<NormalizedPath> potentiallyEmptyFolders,
                                     CancellationToken cancellation )
        {
            var toSuppr = actions.OfType<Suppress>().ToList();
            if( toSuppr.Count > 0 )
            {
                if( deleteAliens )
                {
                    using( monitor.OpenInfo( $"Repositories '{toSuppr.Select( s => s.Uri.ToString() ).Concatenate( "', '" )}' do not belong to this world. Trying to delete them." ) )
                    {
                        foreach( var suppr in actions.OfType<Suppress>() )
                        {
                            if( cancellation.IsCancellationRequested ) break;
                            if( FileHelper.DeleteFolder( monitor, suppr.Path ) )
                            {
                                potentiallyEmptyFolders.Add( suppr.Path.RemoveLastPart() );
                            }
                        }
                    }
                }
                else
                {
                    monitor.Info( $"""
                    Following repositories don't belong to this world:
                        - {toSuppr.Select( s => $"{s.Uri} in '{s.Path}'" ).Concatenate( Environment.NewLine )}
                    They should be deleted.
                    """ );
                }
            }
        }

        static void DeletePotentiallyEmptyFolders( IActivityMonitor monitor, HashSet<NormalizedPath> potentiallyEmptyFolders )
        {
            using( monitor.OpenDebug( $"Trying to remove {potentiallyEmptyFolders.Count} potentially empty folders." ) )
            {
                int count = 0;
                foreach( var path in potentiallyEmptyFolders )
                {
                    try
                    {
                        Directory.Delete( path );
                        monitor.Debug( $"Removed empty folder '{path}'." );
                        ++count;
                    }
                    catch( Exception ex )
                    {
                        monitor.Debug( $"Failed to remove '{path}'.", ex );
                    }
                }
                if( count > 0 ) monitor.Trace( $"Removed {count} empty folders." );
            }
        }
    }

    /// <summary>
    /// Updates the layout of the current world from existing folders and repositories.
    /// <para>
    /// A missing repository is not removed from the World (a warning is emitted): "ckli repo remove" must be used.
    /// </para>
    /// <para>
    /// This can be called only if <see cref="CanChangeLayout"/> is true otherwise an <see cref="InvalidOperationException"/> is thrown.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>True on success, false otherwise.</returns>
    public bool XifLayout( IActivityMonitor monitor )
    {
        Throw.CheckState( CanChangeLayout );
        var actions = CreateFixOrXifLayoutRoadMap( monitor, fix: false );
        if( actions == null ) return false;
        // A missing repository is not removed from the World: "ckli repo remove" checks that it can leave the World
        // (its published versions are checked by the plugins), this needs its clone.
        foreach( var s in actions.OfType<Suppress>() )
        {
            var name = s.Path.LastPart;
            monitor.Warn( $"""
                Repository '{name}' ({s.Uri}) is missing: 'layout xif' doesn't remove a repository from the World.
                Run 'ckli layout fix' to clone it back, then 'ckli repo remove {name}' to remove it.
                """ );
        }
        actions.RemoveAll( a => a is Suppress );
        if( actions.Count == 0 ) return true;
        var message = $"""
            updating '{_name.XmlDescriptionFilePath.LastPart}' in '{_stackRepository.GitDisplayPath}' with:
            {string.Join( Environment.NewLine, actions.Select( a => a.ToString( _name.WorldRoot.Parts.Count ) ) )}
            """;
        using var _ = monitor.OpenInfo( $"XifLayout: {message}" );
        if( !_stackRepository.Commit( monitor, $"Before {message}" ) )
        {
            return false;
        }
        using( _definitionFile.StartEdit() )
        {
            foreach( var a in actions )
            {
                switch( a )
                {
                    case Move m:
                        m.Element.Remove();
                        _definitionFile.AddRepository( monitor, m.NewPath.Parts.Skip( _name.WorldRoot.Parts.Count ), m.Uri, m.Element );
                        break;
                    case Clone c:
                        // The clone path contains the Solution name.
                        var folders = c.Path.Parts.Skip( _name.WorldRoot.Parts.Count ).SkipLast( 1 );
                        _definitionFile.AddRepository( monitor, folders, c.Uri, null );
                        break;
                }
            }
            _definitionFile.RemoveEmptyFolders();
        }
        return !_definitionFile.IsDirty
               || (_definitionFile.SaveFile( monitor ) && _stackRepository.Commit( monitor, "After XifLayout." ));
    }

    abstract record LayoutAction( NormalizedPath Path, Uri Uri )
    {
        public abstract string ToString( int skippedPathParts );
    }
    sealed record Clone( NormalizedPath Path, Uri Uri ) : LayoutAction( Path, Uri )
    {
        public override string ToString( int skippedPathParts ) => $"New repository '{Path.Parts.Skip( skippedPathParts ).Concatenate( '/' )}' ({Uri})";
    }
    sealed record Suppress( NormalizedPath Path, Uri Uri ) : LayoutAction( Path, Uri )
    {
        public override string ToString( int skippedPathParts ) => $"Suppressing '{Path.Parts.Skip( skippedPathParts ).Concatenate( '/' )}' ({Uri})";
    }
    sealed record Move( NormalizedPath Path, Uri Uri, NormalizedPath NewPath, XElement Element, bool FixedCase ) : LayoutAction( Path, Uri )
    {
        public override string ToString( int skippedPathParts ) => $"{(FixedCase ? "Fixing case in" : "Moving")} '{Path.Parts.Skip( skippedPathParts ).Concatenate( '/' )}' to '{NewPath.Parts.Skip( skippedPathParts ).Concatenate( '/' )}'.";
    }

    List<LayoutAction>? CreateFixOrXifLayoutRoadMap( IActivityMonitor monitor, bool fix, bool emitNoActionMessage = true )
    {
        var physicalLayout = ReadPhysicalLayout( monitor, !fix );
        if( physicalLayout == null ) return null;
        var actions = CreateFixOrXifLayoutRoadMap( physicalLayout, _layout, fix );
        if( emitNoActionMessage && actions.Count == 0 )
        {
            monitor.Info( ScreenType.ScreenTag, $"Layout '{_stackRepository.GitDisplayPath}/{_name.XmlDescriptionFilePath.LastPart}' is up-to-date with folders and repositories in '{_name.WorldRoot}'." );
        }
        return actions;
    }

    static List<LayoutAction> CreateFixOrXifLayoutRoadMap( Dictionary<Uri, NormalizedPath> physicalLayout,
                                                           IReadOnlyList<RepoLayout> logicalLayout,
                                                           bool fix )
    {

        var result = new List<LayoutAction>();
        foreach( var (url, element, path) in logicalLayout )
        {
            if( !physicalLayout.TryGetValue( url, out var exist ) )
            {
                result.Add( fix ? new Clone( path, url ) : new Suppress( path, url ) );
            }
            else
            {
                if( exist != path )
                {
                    bool fixedCase = exist.Path.Equals( path, StringComparison.OrdinalIgnoreCase );
                    var to = path;
                    if( !fix )
                    {
                        // xif: swap the source/target paths.
                        (exist, to) = (to, exist.RemoveLastPart());
                    }
                    result.Add( new Move( exist, url, to, element, fixedCase ) );
                }
                physicalLayout.Remove( url );
            }
        }
        foreach( var (uri, path) in physicalLayout )
        {
            result.Add( fix ? new Suppress( path, uri ) : new Clone( path, uri ) );
        }
        return result;
    }

    Dictionary<Uri, NormalizedPath>? ReadPhysicalLayout( IActivityMonitor monitor, bool forXif )
    {
        var result = new Dictionary<Uri, NormalizedPath>( GitRepositoryKey.OrdinalIgnoreCaseUrlEqualityComparer );
        var nativeWorldRootPath = Path.GetFullPath( _name.WorldRoot ) + Path.DirectorySeparatorChar;
        // The other worlds of the stack have their own root folder below the StackRoot (which is the default
        // world's root): they are not part of this world's physical layout. Without this, the default world of
        // a stack with a cloned LTS world sees the LTS world's repositories as misplaced and moves them into
        // itself (and "layout xif" adopts them in its definition file).
        var otherWorldRoots = _name.Stack.WorldNames
                                         .Where( n => n.LTSName != _name.LTSName )
                                         .Select( n => Path.GetFullPath( n.WorldRoot ) )
                                         .ToHashSet( StringComparer.OrdinalIgnoreCase );
        if( Read( monitor, this, nativeWorldRootPath, nativeWorldRootPath, otherWorldRoots, result, forXif ) )
        {
            return result;
        }
        return null;

        static bool Read( IActivityMonitor monitor,
                          World world,
                          string path,
                          string nativeWorldRootPath,
                          HashSet<string> otherWorldRoots,
                          Dictionary<Uri, NormalizedPath> result,
                          bool forXif )
        {
            bool success = true;
            foreach( var p in Directory.EnumerateDirectories( path, "*", SearchOption.TopDirectoryOnly ) )
            {
                Throw.DebugAssert( p.StartsWith( nativeWorldRootPath ) );
                var subFolder = p.AsSpan( nativeWorldRootPath.Length );
                if( subFolder.Equals( StackRepository.PublicStackName, StringComparison.OrdinalIgnoreCase )
                    || subFolder.Equals( StackRepository.PrivateStackName, StringComparison.OrdinalIgnoreCase ) )
                {
                    // The Stack repository must not appear in the physical layout.
                    continue;
                }
                if( subFolder.Equals( WipFolderName, StringComparison.OrdinalIgnoreCase ) )
                {
                    // The world root's work-in-progress folder is fully ignored, whatever it contains.
                    continue;
                }
                if( otherWorldRoots.Contains( p ) )
                {
                    // Another world of the stack: its repositories belong to it, not to this world.
                    monitor.Debug( $"Skipping world folder '{new NormalizedPath( p ).LastPart}'." );
                    continue;
                }
                var pGitConfig = p + "/.git/config";
                if( File.Exists( pGitConfig ) )
                {
                    var uri = ReadOriginUri( monitor, world, pGitConfig, forXif );
                    if( uri != null )
                    {
                        if( result.TryGetValue( uri, out var exists ) )
                        {
                            monitor.Error( $"""
                                Duplicate repository found for origin '{uri}'.
                                Cloned at '{exists}'
                                And at '{new NormalizedPath( p )}'.
                                Please remove one of them before retrying.
                                """ );
                            success = false;
                        }
                        else
                        {
                            var nP = new NormalizedPath( p );
                            if( nP.LastPart.Equals( StackRepository.PublicStackName, StringComparison.OrdinalIgnoreCase )
                                || nP.LastPart.Equals( StackRepository.PrivateStackName, StringComparison.OrdinalIgnoreCase ) )
                            {
                                monitor.Warn( $"""
                                              Found a '{nP.LastPart}' folder inside world '{world.Name}' at '{nP}'.
                                              A stack cannot be inside another stack.
                                              This is ignored but should be fixed by removing this folder.
                                              """ );
                            }
                            else
                            {
                                result.Add( uri, nP );
                            }
                        }
                    }
                    else
                    {
                        success = false;
                    }
                }
                else
                {
                    success &= Read( monitor, world, p, nativeWorldRootPath, otherWorldRoots, result, forXif );
                }
            }
            return success;

            static Uri? ReadOriginUri( IActivityMonitor monitor, World world, string gitConfigPath, bool forXif )
            {
                // Really crappy... But I want this to be fast.
                // Will see if it happens to be an issue.
                const string remoteOriginSection = "[remote \"origin\"]";
                var config = File.ReadAllText( gitConfigPath ).AsSpan();
                var idx = config.IndexOf( remoteOriginSection );
                if( idx >= 0 )
                {
                    Throw.DebugAssert( remoteOriginSection.Length == 17 );
                    idx += 17;
                    var maxIdx = config.Slice( idx ).IndexOf( '[' );
                    if( maxIdx < 0 ) maxIdx = config.Length - idx;
                    var s = config.Slice( idx, maxIdx );
                    idx = s.IndexOf( "url = " );
                    if( idx >= 0 )
                    {
                        s = s.Slice( idx + 6 );
                        maxIdx = s.IndexOfAny( "\r\n\t" );
                        if( maxIdx < 0 ) maxIdx = s.Length;
                        var sUri = new string( s.Slice( 0, maxIdx ) );
                        if( Uri.TryCreate( sUri, UriKind.Absolute, out var uri ) )
                        {
                            return CheckUri( monitor, uri, gitConfigPath, forXif );
                        }
                    }
                }
                monitor.Debug( $"Unable to read remote url from '{gitConfigPath}'. Using Git api." );

                var workingFolder = Path.GetDirectoryName( Path.GetDirectoryName( gitConfigPath ) );
                Throw.DebugAssert( workingFolder != null );
                // We use the cache if possible: the Repo will potentially be reused.
                var repo = world.TryLoadDefinedGitRepository( monitor, workingFolder, mustExist: false );
                if( repo != null )
                {
                    Throw.DebugAssert( "Already validated.", GitRepositoryKey.GetRepositoryUrlError( repo.OriginUrl ) == null );
                    return repo.OriginUrl;
                }
                // No luck: there is a layout issue!
                var r = GitRepository.OpenWorkingFolder( monitor, workingFolder, warnOnly: false );
                if( r != null )
                {
                    r.Value.Repository.Dispose();
                    return CheckUri( monitor, r.Value.OriginUrl, gitConfigPath, forXif );
                }
                return null;
            }
        }

        static Uri? CheckUri( IActivityMonitor monitor, Uri url, string gitConfigPath, bool forXif )
        {
            var urlError = GitRepositoryKey.GetRepositoryUrlError( url );
            if( urlError != null )
            {
                monitor.Error( $"""
                    Invalid origin url in '{gitConfigPath}':
                    {urlError}
                    """ );
            }
            else if( forXif )
            {
                var repoName = Path.GetFileName( url.ToString().AsSpan() );
                Throw.DebugAssert( gitConfigPath.EndsWith( "/.git/config" ) && "/.git/config".Length == 12 );
                int idxExpectedRepoName = gitConfigPath.Length - 12 - repoName.Length;
                if( idxExpectedRepoName < 0
                    || !gitConfigPath.AsSpan( idxExpectedRepoName, repoName.Length ).Equals( repoName, StringComparison.OrdinalIgnoreCase ) )
                {
                    monitor.Error( $"""
                        Invalid parent folder name for repository '{repoName}'. The last folder name of the path must end the repository name.
                        Path: {gitConfigPath[..12] }
                        The current layout is not valid and must be fixed.
                        """ );
                    return null;
                }
            }
            return url;
        }
    }

    internal World.Issue? CreateLayoutIssue( IActivityMonitor monitor, IScreen screen )
    {
        var actions = CreateFixOrXifLayoutRoadMap( monitor, fix: true, emitNoActionMessage: false );
        if( actions == null || actions.Count == 0 ) return null;
        var body = screen.ScreenType.Text( string.Join( Environment.NewLine, actions.Select( a => a.ToString( _name.WorldRoot.Parts.Count ) ) ) );
        return new LayoutIssue( $"Repo layout requires {actions.Count} actions.", body );
    }

    sealed class LayoutIssue : World.Issue
    {
        public LayoutIssue( string title, IRenderable body )
            : base( title, body, null, implicitIssue: true )
        {
        }

        protected internal override ValueTask<bool> ExecuteAsync( IActivityMonitor monitor, CKliEnv context, World world, CancellationToken cancellation )
        {
            // Never deletes the repositories that don't belong to the world: only "ckli layout fix --delete-aliens" does.
            return ValueTask.FromResult( world.FixLayout( monitor, deleteAliens: false, out _ ) );
        }
    }

}
