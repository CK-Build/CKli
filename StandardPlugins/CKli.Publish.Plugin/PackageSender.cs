using CK.Core;
using CK.Packaging.Abstractions;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Core;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.Publish.Plugin;

/// <summary>
/// The outcome of a <see cref="PackageSender.SendAsync"/>.
/// </summary>
enum SendResult
{
    /// <summary>
    /// The packages are on every feed that accepts their version.
    /// </summary>
    Sent,

    /// <summary>
    /// The packages are on the open feeds only: at least one feed that accepts their version is closed (its push
    /// failed in this run, for these packages or for previous ones).
    /// </summary>
    MissingFeeds,

    /// <summary>
    /// Nothing could be pushed: no feed accepts the version or a feed's secret could not be resolved.
    /// </summary>
    Failed
}

/// <summary>
/// Handles the push of NuGet packages to <see cref="NuGetFeed"/> defined
/// by <see cref="ArtifactHandlerPlugin.GetConfiguredNuGetFeeds(IActivityMonitor, out ImmutableArray{NuGetFeed})"/>.
/// <para>
/// A feed whose push fails is closed for the lifetime of this sender (a publication): a quota, an invalid key or an
/// outage applies to every package, so nothing more is pushed to it, while the other feeds go on. Since a closed feed
/// stays closed, the packages of a repository are on a feed only if the ones of its upstreams are there too.
/// </para>
/// </summary>
sealed class PackageSender
{
    readonly ImmutableArray<NuGetFeed> _feeds;
    readonly ArtifactHandlerPlugin _artifactHandler;
    readonly BranchNamespace _branches;
    readonly ISecretsStore _secretsStore;
    readonly Lock _lock;
    // There can be one NuGet client per feed.
    readonly NuGetFeedClient[] _clients;
    // There can be one Sender per existing branch and its CI.
    readonly Sender[] _senders;
    // The names of the feeds whose push failed: nothing more is pushed to them (guarded by _lock).
    readonly List<string> _closedFeeds;

    PackageSender( ImmutableArray<NuGetFeed> feeds, ArtifactHandlerPlugin artifactHandler, BranchModelPlugin branchModel, ISecretsStore secretsStore )
    {
        _feeds = feeds;
        _artifactHandler = artifactHandler;
        _branches = branchModel.BranchNamespace;
        _secretsStore = secretsStore;
        _clients = new NuGetFeedClient[_feeds.Length];
        _senders = new Sender[2 * _branches.Branches.Length];
        _lock = new Lock();
        _closedFeeds = new List<string>();
    }

    /// <summary>
    /// Gets the names of the feeds that are closed: a push to them failed, nothing more is pushed to them.
    /// </summary>
    public IReadOnlyList<string> ClosedFeeds
    {
        get
        {
            lock( _lock ) return _closedFeeds.ToArray();
        }
    }

    bool IsClosed( NuGetFeed feed )
    {
        lock( _lock ) return _closedFeeds.Contains( feed.Name );
    }

    void Close( IActivityMonitor monitor, NuGetFeed feed )
    {
        lock( _lock )
        {
            if( _closedFeeds.Contains( feed.Name ) ) return;
            _closedFeeds.Add( feed.Name );
        }
        monitor.Error( $"Failed to push packages to feed '{feed.Name}': nothing more is pushed to it, the other feeds go on." );
    }

    /// <summary>
    /// Gets the configured feeds, as a published profile records them: the very feeds this sender pushes to.
    /// </summary>
    public ImmutableArray<PublishedFeed> PublishedFeeds => ToPublishedFeeds( _feeds );

    /// <summary>
    /// Maps the configured feeds to the <see cref="PublishedFeed"/> that a <see cref="PublishedProfile"/> records,
    /// in their configuration order. No secret is involved: the <see cref="NuGetFeed.Credentials"/> are only
    /// named (their <see cref="NuGetFeedCredentials.SecretKey"/> is a key in the secrets store) and the
    /// <see cref="NuGetFeed.PublicReadCredentials"/> are not secrets (they are committed in the nuget.config).
    /// </summary>
    /// <param name="feeds">The configured feeds.</param>
    /// <returns>The published feeds.</returns>
    public static ImmutableArray<PublishedFeed> ToPublishedFeeds( ImmutableArray<NuGetFeed> feeds )
    {
        return feeds.Select( f => new PublishedFeed( f.Name,
                                                     f.Url.ToString(),
                                                     f.PushQualityFilter,
                                                     f.Credentials?.SecretKey,
                                                     f.PublicReadCredentials?.UserNameKey,
                                                     f.PublicReadCredentials?.SecretKey ) )
                    .ToImmutableArray();
    }

    /// <summary>
    /// Sens the produced package names with the provided version.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="version">The version of the packages.</param>
    /// <param name="packageNames">The NuGet package names.</param>
    /// <param name="cancel">Cancellation token.</param>
    /// <returns>Whether the packages are on every feed, on the open ones only, or nowhere (error).</returns>
    public Task<SendResult> SendAsync( IActivityMonitor monitor, SVersion version, ImmutableArray<string> packageNames, CancellationToken cancel )
    {
        var b = _branches.FindRequired( monitor, version );
        if( b == null ) return Task.FromResult( SendResult.Failed );
        var s = EnsureSender( monitor, b, version.IsCI );
        if( s == null ) return Task.FromResult( SendResult.Failed );
        return s.SendAsync( monitor, version, packageNames, cancel );
    }

    NuGetFeedClient? EnsureClient( IActivityMonitor monitor, NuGetFeed feed )
    {
        Throw.DebugAssert( _feeds.Contains( feed ) && feed.Credentials != null );
        int idx = _feeds.IndexOf( feed );
        ref var c = ref _clients[idx];
        // The feed resolves its own API key: it is the one that knows that its Credentials.SecretKey is
        // a key in the store (unlike its PublicReadCredentials, which are used as is).
        c ??= feed.CreatePushClient( monitor, _secretsStore );
        return c;
    }

    Sender? EnsureSender( IActivityMonitor monitor, BranchName branch, bool isCI )
    {
        int idx = branch.Index;
        if( isCI ) ++idx;
        ref var sender = ref _senders[idx];
        if( sender == null )
        {
            lock( _lock )
            {
                if( sender == null )
                {
                    var clients = new List<(NuGetFeed, NuGetFeedClient)>();
                    foreach( var f in _feeds.Where( f => f.CanPush( branch.VersionKind, isCI ) ) )
                    {
                        // A null client is a secret that could not be resolved: CreatePushClient has said so.
                        var client = EnsureClient( monitor, f );
                        if( client == null )
                        {
                            return null;
                        }
                        clients.Add( (f, client) );
                    }
                    if( clients.Count == 0 )
                    {
                        var name = $"'{branch.VersionKind.ToKindName()}' versions";
                        if( isCI ) name = "ci build of " + name;
                        // CanPush is false for a feed without <Credentials /> (nothing can ever be pushed to it)
                        // and for one whose PushQualityFilter rejects this kind: name both, the fix differs.
                        monitor.Error( $"""
                                        No configured NuGet feed accepts {name}.
                                        A feed can be pushed to only when it has a <Credentials SecretKey="..." /> element
                                        and a PushQualityFilter that accepts this version kind.
                                        """ );
                        return null;
                    }
                    sender = new Sender( this, clients );
                }
            }
        }
        return sender;
    }

    /// <summary>
    /// Creates a <see cref="PackageSender"/>.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="artifactHandler">The artifact handler.</param>
    /// <param name="branchModel">The branch model.</param>
    /// <param name="secretsStore">The secrets store.</param>
    /// <returns>The sender or null on error.</returns>
    public static PackageSender? Create( IActivityMonitor monitor, ArtifactHandlerPlugin artifactHandler, BranchModelPlugin branchModel, ISecretsStore secretsStore )
    {
        if( !artifactHandler.GetConfiguredNuGetFeeds( monitor, out var feeds ) )
        {
            return null;
        }
        return new PackageSender( feeds, artifactHandler, branchModel, secretsStore );
    }


    /// <summary>
    /// A Sender can send packages with the same <see cref="CSVersionKind"/> and CI flag to one or more NuGet client.
    /// </summary>
    sealed class Sender
    {
        readonly PackageSender _owner;
        readonly List<(NuGetFeed Feed, NuGetFeedClient Client)> _clients;

        public Sender( PackageSender owner, List<(NuGetFeed, NuGetFeedClient)> clients )
        {
            _owner = owner;
            _clients = clients;
        }

        public async Task<SendResult> SendAsync( IActivityMonitor monitor, SVersion version, ImmutableArray<string> packageNames, CancellationToken cancel )
        {
            var fileNames = packageNames.Select( p => _owner._artifactHandler.LocalNuGetPath.AppendPart( $"{p}.{version}.nupkg" ).Path ).ToArray();
            var open = _clients.Where( c => !_owner.IsClosed( c.Feed ) ).ToArray();
            using( monitor.OpenInfo( $"Pushing {fileNames.Length} packages to {open.Length} feeds." ) )
            {
                if( open.Length < _clients.Count )
                {
                    monitor.Info( $"Closed feed(s) skipped: '{_clients.Where( c => !open.Contains( c ) ).Select( c => c.Feed.Name ).Concatenate( "', '" )}'." );
                }
                // Parallel only by client.
                var allTasks = open.Select( c => c.Client.PushAsync( monitor.ParallelLogger, fileNames, skipDuplicate: true, cancel ) ).ToArray();
                var results = await Task.WhenAll( allTasks ).ConfigureAwait( false );
                bool allSent = open.Length == _clients.Count;
                for( int i = 0; i < results.Length; ++i )
                {
                    if( !results[i] )
                    {
                        _owner.Close( monitor, open[i].Feed );
                        allSent = false;
                    }
                }
                return allSent ? SendResult.Sent : SendResult.MissingFeeds;
            }
        }

    }

}

