using CK.Core;
using CKli.Core;
using System;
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
                      A repository of the current World cannot be archived (pushing to it would fail): remove it from
                      the World with 'ckli repo remove <name> --archive'. A repository that is no longer in the World is
                      designated by its url.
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
        if( !StackRepository.OpenWorldFromPath( monitor, context, out var stack, out var world, skipPullStack: true ) )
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
                        Use 'ckli repo remove {layout.Path.LastPart} --archive' to remove it from the World and archive it.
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
            else if( archive && IsSameUrl( url, stack.OriginUrl ) )
            {
                monitor.Error( $"'{url}' is the Stack repository: it cannot be archived." );
                return false;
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
    internal static async Task<bool> SetArchivedAsync( IActivityMonitor monitor,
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
