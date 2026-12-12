using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli;

/// <summary>
/// "ckli remote archive" and "ckli remote unarchive": archives or unarchives a remote repository.
/// </summary>
sealed class CKliRemoteArchive : Command
{
    readonly bool _archive;

    public CKliRemoteArchive( bool archive )
        : base( null,
                archive ? "remote archive" : "remote unarchive",
                archive
                    ? """
                      [World] Archives a remote repository: it becomes read-only on its hosting provider.
                      A repository that a World of the Stack still defines cannot be archived: its versions may still
                      need a fix there and pushing to it would fail. Remove it from every World first ('ckli repo remove
                      <name>' checks that its versions in that World are dead), then archive it by its url.
                      The Stack repository is pulled first: the check reads the latest definitions of the Worlds.
                      When the hosting provider cannot archive a repository, this only emits a warning.
                      """
                    : """
                      [World] Unarchives a remote repository: it can be pushed to again.
                      The repository is a repository of the current World (its name or url) or any url.
                      When the hosting provider cannot archive a repository, this only emits a warning.
                      """,
                [("nameOrUrl", archive
                                ? "Url of the remote repository to archive."
                                : "Name or url of the repository of the current World, or url of any remote repository.")],
                [],
                [],
                summary: archive
                            ? "[World] Archives a remote repository that is not in the current World."
                            : "[World] Unarchives a remote repository." )
    {
        _archive = archive;
    }

    protected internal override ValueTask<bool> HandleCommandAsync( IActivityMonitor monitor,
                                                                    CKliEnv context,
                                                                    CommandLineArguments cmdLine,
                                                                    CancellationToken scopeAlive )
    {
        string nameOrUrl = cmdLine.EatArgument();
        if( !cmdLine.Close( monitor ) )
        {
            return ValueTask.FromResult( false );
        }
        return new ValueTask<bool>( RunAsync( monitor, this, context, nameOrUrl, _archive, scopeAlive ) );
    }

    static async Task<bool> RunAsync( IActivityMonitor monitor,
                                      Command command,
                                      CKliEnv context,
                                      string nameOrUrl,
                                      bool archive,
                                      CancellationToken scopeAlive )
    {
        // Archiving checks the definitions of every World of the Stack: they must be the latest ones (a World may have
        // been created, or may still define the repository, on the remote Stack only).
        if( !StackRepository.OpenWorldFromPath( monitor, context, out var stack, out var world, skipPullStack: !archive ) )
        {
            return false;
        }
        try
        {
            world.SetExecutingCommand( command, scopeAlive );
            Uri? url;
            if( world.TryFindLayout( nameOrUrl, out var layout ) )
            {
                if( archive )
                {
                    monitor.Error( $"""
                        Repository '{layout.Path.LastPart}' is in World '{world.Name.FullName}': an archived repository is read-only and pushing to it would fail.
                        Remove it from the World first ('ckli repo remove {layout.Path.LastPart}'), then archive it ('ckli remote archive {layout.Url}').
                        """ );
                    return false;
                }
                url = layout.Url;
            }
            else if( !Uri.TryCreate( nameOrUrl, UriKind.Absolute, out url ) )
            {
                monitor.Error( $"'{nameOrUrl}' is neither a repository of World '{world.Name.FullName}' nor an absolute url." );
                return false;
            }
            else if( archive )
            {
                if( IsSameUrl( url, stack.OriginUrl ) )
                {
                    monitor.Error( $"'{url}' is the Stack repository: it cannot be archived." );
                    return false;
                }
                if( !CheckInNoOtherWorld( monitor, stack, world.Name, url, url.ToString() ) )
                {
                    return false;
                }
            }
            return await SetArchivedAsync( monitor, context, url, stack.IsPublic, archive, scopeAlive ).ConfigureAwait( false );
        }
        finally
        {
            stack.Dispose();
        }
    }

    static bool IsSameUrl( Uri u1, Uri u2 ) => u1.ToString().TrimEnd( '/' ).Equals( u2.ToString().TrimEnd( '/' ), StringComparison.OrdinalIgnoreCase );

    /// <summary>
    /// Checks that no World of the Stack other than <paramref name="current"/> defines the remote repository: the
    /// same remote serves every World that defines it (a Long Term Support World fixes the older versions), and an
    /// archived repository is read-only. Its versions there may still need a fix and that World could no more push.
    /// <para>
    /// The <paramref name="current"/> World is the one the command runs in: its repositories are designated by their
    /// name and refused by the command itself.
    /// </para>
    /// <para>
    /// Each World's "repo remove" checks that the published versions of the repository in its version range are dead:
    /// once no World defines the repository, all its versions have been checked.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="stack">The Stack.</param>
    /// <param name="current">The current World.</param>
    /// <param name="url">The remote repository url.</param>
    /// <param name="displayName">The repository name to display.</param>
    /// <returns>True when no other World defines the repository, false otherwise (an error is logged).</returns>
    static bool CheckInNoOtherWorld( IActivityMonitor monitor, StackRepository stack, WorldName current, Uri url, string displayName )
    {
        var users = new List<LocalWorldName>();
        foreach( var w in stack.WorldNames )
        {
            if( w.FullName == current.FullName ) continue;
            var layout = w.LoadDefinitionFile( monitor )?.ReadLayout( monitor );
            if( layout == null )
            {
                monitor.Error( $"Unable to read the definition of World '{w.FullName}': '{displayName}' cannot be archived without checking that this World doesn't use it." );
                return false;
            }
            if( layout.Any( l => IsSameUrl( l.Url, url ) ) )
            {
                users.Add( w );
            }
        }
        if( users.Count == 0 ) return true;
        monitor.Error( $"""
            Repository '{displayName}' is still in World(s) '{users.Select( w => w.FullName ).Concatenate( "', '" )}': an archived repository is read-only, it could no more be pushed to nor fixed from there.
            Remove it from {(users.Count == 1 ? "this World" : "these Worlds")} first ('ckli repo remove <name>' from {(users.Count == 1 ? "its" : "each")} folder, with --allow-lts in a Long Term Support World): the removal checks that its versions there are dead.
            """ );
        return false;
    }

    /// <summary>
    /// Archives or unarchives a remote repository. When its hosting provider cannot archive, this emits a warning
    /// and succeeds.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The context.</param>
    /// <param name="url">The remote repository url.</param>
    /// <param name="isPublic">Whether the repository belongs to a public Stack (selects its access key).</param>
    /// <param name="archive">True to archive, false to unarchive.</param>
    /// <param name="cancellation">The cancellation token.</param>
    /// <returns>True on success, false on error.</returns>
    static async Task<bool> SetArchivedAsync( IActivityMonitor monitor,
                                                       CKliEnv context,
                                                       Uri url,
                                                       bool isPublic,
                                                       bool archive,
                                                       CancellationToken cancellation )
    {
        var key = GitRepositoryKey.Create( monitor, context.SecretsStore, url, isPublic );
        if( key == null || !key.TryGetHostingInfo( monitor, out var provider, out var repoPath ) )
        {
            return false;
        }
        var info = await provider.GetRepositoryInfoAsync( monitor, repoPath, mustExist: false, cancellation ).ConfigureAwait( false );
        if( info == null ) return false;
        if( !info.Exists )
        {
            monitor.Error( $"Remote repository '{url}' doesn't exist." );
            return false;
        }
        if( !provider.CanArchiveRepository )
        {
            monitor.Warn( $"The '{provider.ProviderType}' hosting provider cannot archive a repository: '{url}' is left as-is." );
            return true;
        }
        return await provider.ArchiveRepositoryAsync( monitor, repoPath, archive, cancellation ).ConfigureAwait( false );
    }
}
