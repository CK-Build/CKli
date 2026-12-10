using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Core;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

namespace CKli.VersionTag.Plugin;

public sealed partial class VersionTagPlugin
{
    /// <summary>
    /// Encapsulates the graph of the Repo/Versions as <see cref="RepoReleaseInfo"/> nodes.
    /// </summary>
    public sealed class ReleaseDatabase
    {
        readonly VersionTagPlugin _versionTagPlugin;
        readonly ImmutableArray<VersionTagInfo> _allVersionTagInfos;
        readonly Dictionary<RepoKey, RepoReleaseInfo> _releaseInfo;
        readonly Lock _dbLock;
        Dictionary<PackageInstance, RepoKey>? _producedIndex;

        internal ReleaseDatabase( VersionTagPlugin versionTag, ImmutableArray<VersionTagInfo> versionTagInfos )
        {
            _versionTagPlugin = versionTag;
            _allVersionTagInfos = versionTagInfos;
            _releaseInfo = new Dictionary<RepoKey, RepoReleaseInfo>();
            _dbLock = new Lock();
        }

        internal ArtifactHandlerPlugin ArtifactHandlerPlugin => _versionTagPlugin._artifactHandlerPlugin;

        internal BranchModelPlugin BranchModelPlugin => _versionTagPlugin._branchModel;

        /// <summary>
        /// Gets the <see cref="RepoReleaseInfo"/> for a <see cref="TagCommit.Version"/> or its <see cref="TagCommit.CI0Version"/>.
        /// The version must not be a +fake or an <see cref="System.ArgumentException"/> is thrown.
        /// </summary>
        /// <param name="monitor">The monitor.</param>
        /// <param name="tagCommit">The existing, non fake, tag commit.</param>
        /// <param name="ci0version">True to consider the <see cref="TagCommit.CI0Version"/> instead of the <see cref="TagCommit.Version"/>.</param>
        /// <returns>The information.</returns>
        public RepoReleaseInfo GetReleaseInfo( IActivityMonitor monitor, TagCommit tagCommit, bool ci0version = false )
        {
            var v = ci0version ? tagCommit.CI0Version : tagCommit.Version;
            if( v == null )
            {
                Throw.ArgumentException( nameof( ci0version ), $"{tagCommit} has no ci.0 version." );
            }
            Throw.CheckArgument( !v.HasFakeMetadata );
            lock( _dbLock )
            {
                return GetReleasedInfo( monitor, new RepoKey( tagCommit, v ) );
            }
        }

        RepoReleaseInfo GetReleasedInfo( IActivityMonitor monitor, RepoKey key )
        {
            Throw.DebugAssert( _dbLock.IsHeldByCurrentThread );
            if( !_releaseInfo.TryGetValue( key, out var r ) )
            {
                BuildContentInfo? content = key.TagCommit.BuildContentInfo;
                Throw.DebugAssert( "TagCommit is not a +fake.", content != null );
                var directProducers = new List<RepoReleaseInfo>();
                // The producers of the producers: a producer that appears here is not a direct one.
                var transitiveProducers = new HashSet<RepoReleaseInfo>();
                Dictionary<PackageInstance, RepoKey> producedIndex = EnsureProducedIndex();
                foreach( var consumed in content.Consumed )
                {
                    // If we can't find a producer for a consumed package, it is an external package.
                    if( producedIndex.TryGetValue( consumed, out RepoKey producerKey ) )
                    {
                        var p = GetReleasedInfo( monitor, producerKey );
                        if( !directProducers.Contains( p ) )
                        {
                            directProducers.Add( p );
                            transitiveProducers.UnionWith( p.AllProducers );
                        }
                    }
                }
                // The closure: the consumed producers and their own producers.
                var allProducers = new HashSet<RepoReleaseInfo>( transitiveProducers );
                allProducers.UnionWith( directProducers );
                directProducers.RemoveAll( transitiveProducers.Contains );
                r = new RepoReleaseInfo( this, key, content, directProducers, allProducers );
                _releaseInfo.Add( key, r );
            }
            return r;
        }

        Dictionary<PackageInstance, RepoKey> EnsureProducedIndex()
        {
            return _producedIndex ??= CreateIndex( _allVersionTagInfos );

            static Dictionary<PackageInstance, RepoKey> CreateIndex( in ImmutableArray<VersionTagInfo> allVersionTagInfos )
            {
                var index = new Dictionary<PackageInstance, RepoKey>();
                foreach( var vInfo in allVersionTagInfos )
                {
                    var r = vInfo.Repo;
                    foreach( TagCommit tc in vInfo.AllTagCommits )
                    {
                        // Filters out +fake without CI0VersionTag.
                        if( tc.BuildContentInfo == null ) continue;
                        if( !tc.IsFakeVersion )
                        {
                            foreach( var packageId in tc.BuildContentInfo.Produced )
                            {
                                AddPackage( index, tc, tc.Version, packageId );
                            }
                        }
                        if( tc.CI0Version != null )
                        {
                            foreach( var packageId in tc.BuildContentInfo.Produced )
                            {
                                AddPackage( index, tc, tc.CI0Version, packageId );
                            }
                        }
                    }
                }
                return index;

                static void AddPackage( Dictionary<PackageInstance, RepoKey> index, TagCommit c, SVersion v, string packageId )
                {
                    var p = new PackageInstance( packageId, v );
                    var repoKey = new RepoKey( c, v );
                    if( !index.TryAdd( p, repoKey ) )
                    {
                        var exists = index[p];
                        Throw.CKException( $"""
                                            Package '{p}' is claimed to be produced by '{exists}' and '{repoKey}'.
                                            One of them lies.
                                            """ );
                    }
                }
            }
        }


        internal HashSet<RepoReleaseInfo> GetAllConsumers( IActivityMonitor monitor, RepoReleaseInfo info )
        {
            lock( _dbLock )
            {
                return EnsureAllConsumers( monitor, info );
            }
        }

        HashSet<RepoReleaseInfo> EnsureAllConsumers( IActivityMonitor monitor, RepoReleaseInfo info )
        {
            Throw.DebugAssert( _dbLock.IsHeldByCurrentThread );
            if( info._allConsumers == null )
            {
                var allConsumers = new HashSet<RepoReleaseInfo>();
                foreach( var id in info.Content.Produced )
                {
                    var p = new PackageInstance( id, info.Version );
                    foreach( var vInfo in _allVersionTagInfos )
                    {
                        foreach( TagCommit tc in vInfo.AllTagCommits )
                        {
                            if( tc.BuildContentInfo != null && tc.BuildContentInfo.Consumed.Contains( p ) )
                            {
                                if( !tc.IsFakeVersion )
                                {
                                    var consumerInfo = GetReleasedInfo( monitor, new RepoKey( tc, tc.Version ) );
                                    allConsumers.Add( consumerInfo );
                                    allConsumers.UnionWith( EnsureAllConsumers( monitor, consumerInfo ) );
                                }
                                if( tc.CI0Version != null )
                                {
                                    var consumerInfo = GetReleasedInfo( monitor, new RepoKey( tc, tc.CI0Version ) );
                                    allConsumers.Add( consumerInfo );
                                    allConsumers.UnionWith( EnsureAllConsumers( monitor, consumerInfo ) );
                                }
                            }
                        }
                    }
                }
                info._allConsumers = allConsumers;
            }
            return info._allConsumers;
        }

        internal IReadOnlyList<RepoReleaseInfo> GetDirectConsumers( IActivityMonitor monitor, RepoReleaseInfo info, IEnumerable<string>? packages = null )
        {
            lock( _dbLock )
            {
                // Collecting in a HashSet: duplicated RepoKey is removed,
                // this handles the Package -> Solution projection.
                var consumers = new HashSet<RepoKey>();
                foreach( var id in packages ?? info.Content.Produced )
                {
                    CollectConsumers( new PackageInstance( id, info.Version ), consumers );
                }
                // Among these consumers, there are transitive dependencies:
                // it is all the (Repo,Version) that consume a package produced by another consumer
                // but recursively:
                // - CK-Core -> CK.Core
                // - CK-ActivityMonitor -> CK.ActivityMonitor
                //      <- CK.Core
                // - CK-Monitoring -> CK.Monitoring
                //      <- CK.ActivityMonitor
                // - CK-XXX
                //      <- CK.Monitoring
                //      <- CK.Core
                // Here, the single direct consumer of CK-Core is CK.ActivityMonitor.
                // A consumer that has another consumer among its producers is reached through it: CK-XXX has
                // CK-ActivityMonitor (and CK-Monitoring) in its AllProducers, it is evicted.
                // Instead of implementing here the mirror of the RepoReleaseInfo (using the EnsureAllConsumers sets), we use
                // the AllProducers sets (the "past") to filter the direct consumers (the "future").
                //
                var consumerInfos = new List<RepoReleaseInfo>();
                foreach( var c in consumers )
                {
                    consumerInfos.Add( GetReleasedInfo( monitor, c ) );
                }
                for( int i = 0; i < consumerInfos.Count; i++ )
                {
                    var candidate = consumerInfos[i];
                    for( int j = 0; j < consumerInfos.Count; j++ )
                    {
                        if( i == j ) continue;
                        var other = consumerInfos[j];
                        if( candidate.AllProducers.Contains( other ) )
                        {
                            consumerInfos.RemoveAt( i-- );
                            break;
                        }
                    }
                }
                return consumerInfos;
            }
        }

        /// <summary>
        /// Gets every release that consumed the package instance (directly).
        /// </summary>
        /// <param name="monitor">The monitor to use.</param>
        /// <param name="package">The package instance.</param>
        /// <returns>The consumers.</returns>
        public IReadOnlyList<RepoReleaseInfo> GetConsumers( IActivityMonitor monitor, PackageInstance package )
        {
            lock( _dbLock )
            {
                var consumers = new HashSet<RepoKey>();
                CollectConsumers( package, consumers );
                return consumers.Select( c => GetReleasedInfo( monitor, c ) ).ToList();
            }
        }

        void CollectConsumers( in PackageInstance p, HashSet<RepoKey> collector )
        {
            foreach( var vInfo in _allVersionTagInfos )
            {
                foreach( TagCommit tc in vInfo.AllTagCommits )
                {
                    if( tc.BuildContentInfo != null && tc.BuildContentInfo.Consumed.Contains( p ) )
                    {
                        collector.Add( new RepoKey(tc, tc.Version) );
                    }
                }
            }
        }
    }


    /// <summary>
    /// Initializes the <see cref="ReleaseDatabase"/>.
    /// This calls <see cref="RepoPluginBase{T}.TryGetAllWithoutIssue(IActivityMonitor, out ImmutableArray{T}, string?)"/>.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>The version database.</returns>
    public ReleaseDatabase? EnsureDatabase( IActivityMonitor monitor )
    {
        if( _releaseDatabase == null && TryGetAllWithoutIssue( monitor, out var allVersionTagInfo ) )
        {
            _releaseDatabase = new ReleaseDatabase( this, allVersionTagInfo );
        }
        return _releaseDatabase;
    }
}
