using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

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
                                  bool IsDead );

    /// <summary>
    /// Displays the published versions of a package.
    /// </summary>
    [Description( """
        Displays the published versions of a package, grouped by the repository that produces it: the state of each
        version (regular, deprecated until its expiration, or dead), the current version and the tombstones.
        """ )]
    [CommandPath( "package info" )]
    public bool PackageInfo( IActivityMonitor monitor,
                             CKliEnv context,
                             [Description( "The package identifier, optionally with a version: 'Id' or 'Id@Version'." )]
                             string package,
                             [Description( JsonScreen.FlagDescription )]
                             bool json = false,
                             [Description( "Lists the releases of the World that consume each version." )]
                             [OptionName( "--consumers,-c" )]
                             bool consumers = false,
                             [Description( "Includes the dead versions (deprecated and expired)." )]
                             bool withDeadVersions = false )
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
                                                  isDead ) );
            }
        }
        if( id == null )
        {
            monitor.Error( $"Package '{packageId}' is not produced by any repository of the World." );
            return false;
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
                        ["state"] = v.IsDead ? "dead" : v.Deprecation != null ? "deprecated" : "regular",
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
}
