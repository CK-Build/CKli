using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace CKli.VersionTag.Plugin;

public sealed partial class VersionTagPlugin
{
    /// <summary>
    /// A published version of a package, as "ckli package info" displays it.
    /// </summary>
    sealed record PackageVersion( Repo Repo,
                                  TagCommit Release,
                                  SVersion Version,
                                  SVersion? CI0Name,
                                  bool IsCurrent,
                                  bool IsTombstone,
                                  DeprecationEntry? Deprecation,
                                  bool IsDead,
                                  bool IsExpiring );

    /// <summary>
    /// Displays the published versions of a package.
    /// </summary>
    [Description( """
        [World] Displays the published versions of a package, grouped by the repository that produces it: the state of each
        version (regular, deprecated until its expiration, or dead), the current version and the tombstones.
        A package that the World doesn't produce is external: its versions are the ones the World consumed and the ones
        in the NuGet global cache (with the metadata of their nuspec), and the ones of the World's feeds with --feeds.
        """ )]
    [CommandPath( "package info" )]
    public async Task<bool> PackageInfo( IActivityMonitor monitor,
                             CKliEnv context,
                             [Description( "The package identifier, optionally with a version: 'Id' or 'Id@Version'." )]
                             string package,
                             [Description( JsonScreen.FlagDescription )]
                             bool json = false,
                             [Description( "Lists the releases of the World that consume each version." )]
                             [OptionName( "--consumers,-c" )]
                             bool consumers = false,
                             [Description( "Includes the dead versions (deprecated and expired)." )]
                             bool withDeadVersions = false,
                             [Description( "For an external package: also reads the versions published on the World's NuGet feeds." )]
                             bool feeds = false )
    {
        if( !context.CheckJsonFlag( monitor, json, out var jsonScreen ) )
        {
            return false;
        }
        var packageId = package;
        SVersion? version = null;
        int idx = package.IndexOf( '@' );
        if( idx >= 0 )
        {
            packageId = package.Substring( 0, idx );
            if( !SVersion.TryParse( package.Substring( idx + 1 ), out version ) )
            {
                monitor.Error( $"Unable to parse the version of '{package}': {version.ErrorMessage}" );
                return false;
            }
        }
        if( !TryGetAllWithoutIssue( monitor, out var allInfos ) )
        {
            return false;
        }
        var versions = new List<PackageVersion>();
        string? id = null;
        foreach( var info in allInfos )
        {
            foreach( var tc in info.AllTagCommits.OrderByDescending( tc => tc.IsFakeVersion ? tc.CI0Version : tc.Version ) )
            {
                if( tc.IsBuildingOrLocal || (tc.IsFakeVersion && tc.CI0Version == null) || tc.BuildContentInfo == null ) continue;
                var found = tc.BuildContentInfo.Produced.FirstOrDefault( p => p.Equals( packageId, StringComparison.OrdinalIgnoreCase ) );
                if( found == null ) continue;
                id = found;
                // The release of a "+fake" base is published under its "--ci.0" name only.
                var v = tc.IsFakeVersion ? tc.CI0Version! : tc.Version.SetBuildMetaData( null );
                var ci0Name = tc.IsFakeVersion ? null : tc.CI0Version;
                if( version != null && version != v && version != ci0Name ) continue;
                bool isDead = tc.DeprecatedInfo?.IsDead( found ) ?? false;
                if( isDead && !withDeadVersions && version == null ) continue;
                var deprecation = tc.DeprecatedInfo?.Entries.Where( e => e.Covers( found ) ).MinBy( e => e.Expiration );
                versions.Add( new PackageVersion( info.Repo,
                                                  tc,
                                                  v,
                                                  ci0Name,
                                                  info.CurrentStable == tc,
                                                  TombstoneDetector?.IsTombstone( monitor, tc, found ) ?? false,
                                                  deprecation,
                                                  isDead,
                                                  tc.DeprecatedInfo?.IsExpiring( found ) ?? false ) );
            }
        }
        if( id == null )
        {
            return await ExternalPackageInfoAsync( monitor, context, jsonScreen, allInfos, packageId, version, consumers, feeds ).ConfigureAwait( false );
        }
        if( version != null && versions.Count == 0 )
        {
            monitor.Error( $"Version '{version}' of package '{id}' has not been published." );
            return false;
        }
        var releaseDatabase = consumers ? EnsureDatabase( monitor ) : null;
        if( consumers && releaseDatabase == null )
        {
            return false;
        }
        IReadOnlyList<RepoReleaseInfo> GetConsumers( PackageVersion v )
        {
            Throw.DebugAssert( releaseDatabase != null && id != null );
            var result = releaseDatabase.GetConsumers( monitor, new PackageInstance( id, v.Version ) ).ToList();
            if( v.CI0Name != null ) result.AddRange( releaseDatabase.GetConsumers( monitor, new PackageInstance( id, v.CI0Name ) ) );
            return result;
        }
        var byRepo = versions.GroupBy( v => v.Repo ).ToList();
        if( jsonScreen != null )
        {
            jsonScreen.SetData( "package", JsonValue.Create( id ) );
            var producers = new JsonArray();
            foreach( var g in byRepo )
            {
                var vs = new JsonArray();
                foreach( var v in g )
                {
                    var o = new JsonObject
                    {
                        ["version"] = v.Version.ToString(),
                        ["ci0Name"] = v.CI0Name?.ToString(),
                        ["state"] = v.IsDead ? "dead" : v.IsExpiring ? "expiring" : v.Deprecation != null ? "deprecated" : "regular",
                        ["current"] = v.IsCurrent,
                        ["tombstone"] = v.IsTombstone,
                        ["expiration"] = v.Deprecation?.Expiration.ToString( "o" ),
                        ["reason"] = v.Deprecation?.Reason
                    };
                    if( consumers )
                    {
                        o["consumers"] = new JsonArray( GetConsumers( v ).Select( c => (JsonNode)new JsonObject
                        {
                            ["repo"] = c.Repo.DisplayPath.LastPart,
                            ["version"] = c.Version.ToString()
                        } ).ToArray() );
                    }
                    vs.Add( o );
                }
                producers.Add( new JsonObject
                {
                    ["repo"] = g.Key.DisplayPath.LastPart,
                    ["url"] = g.Key.OriginUrl.ToString(),
                    ["versions"] = vs
                } );
            }
            jsonScreen.SetData( "producers", producers );
            return true;
        }
        context.Screen.Display( s =>
        {
            var lines = new List<IRenderable>();
            foreach( var g in byRepo )
            {
                lines.Add( s.Text( $"Package '{id}' is produced by '{g.Key.DisplayPath}' ({g.Key.OriginUrl}):" ) );
                foreach( var v in g )
                {
                    var text = $"v{v.Version}";
                    if( v.CI0Name != null ) text += $" (and v{v.CI0Name})";
                    if( v.IsCurrent ) text += " (current version)";
                    if( v.IsTombstone ) text += " (tombstone)";
                    if( v.IsDead ) text += $" dead since {v.Deprecation!.Expiration:o}: {v.Deprecation.Reason}";
                    else if( v.IsExpiring ) text += $" expired on {v.Deprecation!.Expiration:o}, not cleaned: {v.Deprecation.Reason}";
                    else if( v.Deprecation != null ) text += $" deprecated until {v.Deprecation.Expiration:o}: {v.Deprecation.Reason}";
                    lines.Add( s.Text( text ).Box( marginLeft: 2 ) );
                    if( consumers )
                    {
                        var cs = GetConsumers( v );
                        lines.Add( s.Text( cs.Count == 0
                                            ? "(no consumer in the World)"
                                            : $"consumed by {cs.Select( c => c.ToString() ).Concatenate()}" ).Box( marginLeft: 6 ) );
                    }
                }
            }
            if( versions.Count == 0 )
            {
                lines.Add( s.Text( $"Package '{id}': every published version is dead (use --with-dead-versions to list them)." ) );
            }
            return s.Unit.AddBelow( lines );
        } );
        return true;
    }

    /// <summary>
    /// A version of an external package: where it has been seen.
    /// </summary>
    sealed class ExternalVersion
    {
        public required SVersion Version { get; init; }
        public bool IsConsumed { get; set; }
        public NuGetHelper.Cache.NuspecMetadata? Cached { get; set; }
        public List<string> Feeds { get; } = new();
    }

    async Task<bool> ExternalPackageInfoAsync( IActivityMonitor monitor,
                                               CKliEnv context,
                                               JsonScreen? jsonScreen,
                                               System.Collections.Immutable.ImmutableArray<VersionTagInfo> allInfos,
                                               string packageId,
                                               SVersion? version,
                                               bool consumers,
                                               bool feeds )
    {
        var versions = new Dictionary<SVersion, ExternalVersion>();
        ExternalVersion Ensure( SVersion v ) => versions.TryGetValue( v, out var e ) ? e : (versions[v] = new ExternalVersion { Version = v });
        string id = packageId;
        // The versions consumed by the releases of the World.
        foreach( var info in allInfos )
        {
            foreach( var tc in info.AllTagCommits )
            {
                if( tc.BuildContentInfo == null ) continue;
                foreach( var c in tc.BuildContentInfo.Consumed )
                {
                    if( c.PackageId.Equals( packageId, StringComparison.OrdinalIgnoreCase ) )
                    {
                        id = c.PackageId;
                        Ensure( c.Version ).IsConsumed = true;
                    }
                }
            }
        }
        // The versions in the NuGet global cache.
        foreach( var v in NuGetHelper.Cache.GetAvailableVersions( monitor, packageId ) )
        {
            Ensure( v );
        }
        // The versions of the World's feeds.
        if( feeds && _artifactHandlerPlugin.GetConfiguredNuGetFeeds( monitor, out var configuredFeeds ) )
        {
            foreach( var f in configuredFeeds )
            {
                var client = f.CreateReadClient( monitor, context.SecretsStore );
                if( client == null ) continue;
                var feedVersions = await client.GetVersionsAsync( monitor, packageId ).ConfigureAwait( false );
                if( feedVersions == null ) continue;
                foreach( var v in feedVersions ) Ensure( v ).Feeds.Add( f.Name );
            }
        }
        if( versions.Count == 0 )
        {
            monitor.Error( $"""
                Package '{packageId}' is not produced nor consumed by the World, and it is not in the NuGet global cache.{(feeds ? " It is not on the World's feeds." : "")}
                {(feeds ? "" : "Use --feeds to look for it on the World's feeds.")}
                """ );
            return false;
        }
        var selected = versions.Values.Where( v => version == null || v.Version == version ).OrderByDescending( v => v.Version ).ToList();
        if( selected.Count == 0 )
        {
            monitor.Error( $"Version '{version}' of the external package '{id}' is unknown." );
            return false;
        }
        foreach( var v in selected )
        {
            v.Cached = NuGetHelper.Cache.ReadNuspecMetadata( monitor, id, v.Version );
            if( v.Cached != null ) id = v.Cached.PackageId;
        }
        var releaseDatabase = consumers ? EnsureDatabase( monitor ) : null;
        if( consumers && releaseDatabase == null )
        {
            return false;
        }
        IReadOnlyList<RepoReleaseInfo> GetConsumers( ExternalVersion v )
        {
            Throw.DebugAssert( releaseDatabase != null );
            return v.IsConsumed ? releaseDatabase.GetConsumers( monitor, new PackageInstance( id, v.Version ) ) : [];
        }
        // The "producer" is the repository of the nuspec (null when unknown).
        var byRepository = selected.GroupBy( v => v.Cached?.RepositoryUrl ).ToList();
        if( jsonScreen != null )
        {
            jsonScreen.SetData( "package", JsonValue.Create( id ) );
            var producers = new JsonArray();
            foreach( var g in byRepository )
            {
                var vs = new JsonArray();
                foreach( var v in g )
                {
                    var o = new JsonObject
                    {
                        ["version"] = v.Version.ToString(),
                        ["consumed"] = v.IsConsumed,
                        ["cached"] = v.Cached != null,
                        ["feeds"] = new JsonArray( v.Feeds.Select( f => (JsonNode)JsonValue.Create( f ) ).ToArray() ),
                        ["repositoryCommit"] = v.Cached?.RepositoryCommit,
                        ["projectUrl"] = v.Cached?.ProjectUrl,
                        ["authors"] = v.Cached?.Authors,
                        ["description"] = v.Cached?.Description
                    };
                    if( consumers )
                    {
                        o["consumers"] = new JsonArray( GetConsumers( v ).Select( c => (JsonNode)new JsonObject
                        {
                            ["repo"] = c.Repo.DisplayPath.LastPart,
                            ["version"] = c.Version.ToString()
                        } ).ToArray() );
                    }
                    vs.Add( o );
                }
                producers.Add( new JsonObject
                {
                    ["repo"] = null,
                    ["url"] = g.Key,
                    ["external"] = true,
                    ["versions"] = vs
                } );
            }
            jsonScreen.SetData( "producers", producers );
            return true;
        }
        context.Screen.Display( s =>
        {
            var lines = new List<IRenderable>();
            foreach( var g in byRepository )
            {
                lines.Add( s.Text( g.Key != null
                                    ? $"Package '{id}' is external (the World doesn't produce it), from '{g.Key}':"
                                    : $"Package '{id}' is external (the World doesn't produce it):" ) );
                foreach( var v in g )
                {
                    var where = new List<string>();
                    if( v.IsConsumed ) where.Add( "consumed by the World" );
                    if( v.Cached != null ) where.Add( "cached" );
                    if( v.Feeds.Count > 0 ) where.Add( $"on {v.Feeds.Concatenate()}" );
                    lines.Add( s.Text( $"v{v.Version} ({where.Concatenate()})" ).Box( marginLeft: 2 ) );
                    if( v.Cached != null )
                    {
                        var meta = new List<string>();
                        if( v.Cached.Authors != null ) meta.Add( $"by {v.Cached.Authors}" );
                        if( v.Cached.ProjectUrl != null ) meta.Add( v.Cached.ProjectUrl );
                        if( v.Cached.RepositoryCommit != null ) meta.Add( $"commit {v.Cached.RepositoryCommit}" );
                        if( meta.Count > 0 ) lines.Add( s.Text( meta.Concatenate() ).Box( marginLeft: 6 ) );
                    }
                    if( consumers )
                    {
                        var cs = GetConsumers( v );
                        lines.Add( s.Text( cs.Count == 0
                                            ? "(no consumer in the World)"
                                            : $"consumed by {cs.Select( c => c.ToString() ).Concatenate()}" ).Box( marginLeft: 6 ) );
                    }
                }
            }
            return s.Unit.AddBelow( lines );
        } );
        return true;
    }
}
