using CK.Core;
using CKli.Core;
using CKli.ShallowSolution.Plugin;
using CKli.VersionTag.Plugin;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace CKli.HotZone.Plugin;

public sealed partial class HotZonePlugin
{
    /// <summary>
    /// An alive package of a published version: it is not dead (deprecated and expired).
    /// </summary>
    /// <param name="Id">The package identifier.</param>
    /// <param name="Expiration">The day it dies when it is deprecated, null when it is not deprecated.</param>
    /// <param name="IsTombstone">Whether the package is a tombstone (see "ckli project retire").</param>
    public sealed record AlivePackage( string Id, DateOnly? Expiration, bool IsTombstone )
    {
        /// <summary>
        /// Gets whether the deprecation of this package has expired but it has not been cleaned yet.
        /// </summary>
        public bool IsExpiring => Expiration.HasValue && Expiration.Value <= DateOnly.FromDateTime( DateTime.UtcNow );
    }

    /// <summary>
    /// A published version whose packages are not all dead: they may need a fix, that can't be done once the
    /// repository has left the World.
    /// </summary>
    /// <param name="Version">The published version.</param>
    /// <param name="Packages">The alive packages that this version produced.</param>
    /// <param name="IsCurrent">Whether this is the <see cref="VersionTagInfo.CurrentStable"/>.</param>
    public sealed record AliveVersion( SVersion Version, IReadOnlyList<AlivePackage> Packages, bool IsCurrent );

    /// <summary>
    /// Gets the published versions of a repository (not "local/" nor "building/", not "+fake" unless it has a published
    /// "--ci.0" name) that produced at
    /// least one alive package: a package is alive until it is dead (deprecated, its expiration has passed and it has been
    /// cleaned by "ckli version cleanup").
    /// The CI versions and the tombstones are alive like the others: they are published packages.
    /// <para>
    /// The version tags must have no issue (see <see cref="VersionTagInfo.HasIssue"/>) for this to be reliable.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository.</param>
    /// <returns>The alive versions, greatest first (often empty).</returns>
    public IReadOnlyList<AliveVersion> GetAliveVersions( IActivityMonitor monitor, Repo repo )
    {
        var info = _versionTag.Get( monitor, repo );
        var current = info.CurrentStable;
        var result = new List<AliveVersion>();
        foreach( var tc in info.AllTagCommits
                               .Where( tc => (!tc.IsFakeVersion || tc.CI0Version != null) && !tc.IsBuildingOrLocal )
                               .OrderByDescending( tc => tc.Version ) )
        {
            var produced = tc.BuildContentInfo?.Produced ?? [];
            var alive = produced.Where( id => !(tc.DeprecatedInfo?.IsDead( id ) ?? false) ).ToList();
            if( alive.Count == 0 ) continue;
            var tombstones = GetTombstones( monitor, tc.Repo, tc.Commit, alive );
            // The release of a "+fake" base is published under its "--ci.0" name.
            result.Add( new AliveVersion( tc.IsFakeVersion ? tc.CI0Version! : tc.Version,
                                          alive.Select( id => new AlivePackage( id,
                                                                                tc.DeprecatedInfo?.GetExpiration( id ),
                                                                                tombstones.Contains( id ) ) ).ToList(),
                                          tc == current ) );
        }
        return result;
    }

    /// <inheritdoc />
    public bool IsTombstone( IActivityMonitor monitor, TagCommit release, string packageId )
    {
        return GetTombstones( monitor, release.Repo, release.Commit, [packageId] ).Count > 0;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A tombstone is a project of the ".slnx" solution: a commit without it has none. When the solution can't be
    /// read, there is no tombstone (an error is logged).
    /// </remarks>
    public IReadOnlySet<string> GetTombstones( IActivityMonitor monitor, Repo repo, Commit commit, IEnumerable<string> packages )
    {
        var result = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
        var files = _shallowSolution.GetFiles( commit, useWorkingFolder: false );
        if( files.GetFileInfo( new NormalizedPath( $"{repo.DisplayPath.LastPart}.slnx" ) ) == null )
        {
            return result;
        }
        var projects = _shallowSolution.GetRequiredContent( monitor, repo, commit, useWorkingFolder: false )?.Projects.ToList();
        if( projects == null )
        {
            return result;
        }
        foreach( var id in packages )
        {
            if( projects.Any( p => p.Name.Equals( id, StringComparison.OrdinalIgnoreCase )
                                   && IsTombstoneFile( monitor, repo, files, p.Path, id ) ) )
            {
                result.Add( id );
            }
        }
        return result;
    }

    // "ckli repo remove": a repository whose published versions are still alive can't leave the World, unless
    // --allow-alive-versions is specified (the alive versions are then only a warning).
    void OnRepoRemoving( IActivityMonitor monitor, RepoRemovingEventArgs e )
    {
        var repo = e.Repo;
        bool allow = e.AllowAliveVersions;
        var name = repo.DisplayPath.LastPart;
        // The check is only as fresh as the local tags: a version published (or deprecated) from another clone must
        // be seen.
        if( !repo.GitRepository.FetchTags( monitor ) )
        {
            if( !Refuse( $"Unable to fetch the version tags of '{name}': its published versions can't be checked." ) ) return;
        }
        var info = _versionTag.Get( monitor, repo );
        // Without any published version (a repository that only has "+fake" or local versions), an issue doesn't matter.
        if( info.HasIssue
            && (info.HasTagConflicts
                || info.LightweightOrUnreadableRegularTags != null
                || info.AllTagCommits.Any( tc => !tc.IsFakeVersion && !tc.IsBuildingOrLocal )) )
        {
            if( !Refuse( $"The version tags of '{name}' have issues ('ckli issue' displays them): its alive versions can't be reliably determined." ) ) return;
        }
        var alive = GetAliveVersions( monitor, repo );
        if( alive.Count == 0 ) return;

        var lines = alive.Select( a => $"  v{a.Version}: {a.Packages.Select( ToText ).Concatenate()}{(a.IsCurrent ? " (current version)" : "")}" )
                         .Concatenate( Environment.NewLine );
        var advice = new List<string>();
        var current = alive.FirstOrDefault( a => a.IsCurrent );
        if( current != null && current.Packages.Any( p => p.Expiration == null && !p.IsTombstone ) )
        {
            advice.Add( $"""
                        'v{current.Version}' is the current version: only its tombstones can be deprecated. Retire its projects ('ckli project retire')
                        and publish the tombstones first.
                        """ );
        }
        if( alive.Any( a => a.Packages.Any( p => p.Expiration == null ) ) )
        {
            advice.Add( $"Deprecate them ('ckli package deprecate <package>', or 'ckli version deprecate <version>' in '{name}')." );
        }
        if( alive.Any( a => a.Packages.Any( p => p.Expiration != null && !p.IsExpiring ) ) )
        {
            advice.Add( "A deprecated package is alive until its expiration: wait for it, or expire it now ('--allow-update --immediate')." );
        }
        if( alive.Any( a => a.Packages.Any( p => p.IsExpiring ) ) )
        {
            advice.Add( "An expired package is alive until it is cleaned: run 'ckli version cleanup'." );
        }
        Refuse( $"""
                 {alive.Count} published version(s) of '{name}' are still alive: they may need a fix that can't be done once the repository is removed.
                 {lines}
                 {advice.Concatenate( Environment.NewLine )}
                 """ );

        static string ToText( AlivePackage p )
        {
            var s = p.IsTombstone ? $"{p.Id} (tombstone)" : p.Id;
            return p.Expiration == null
                    ? s
                    : p.IsExpiring
                        ? $"{s} (expired on {p.Expiration.Value:o}, not cleaned)"
                        : $"{s} (deprecated until {p.Expiration.Value:o})";
        }

        // Returns false when the removal is refused: the error is logged and the event is failed.
        bool Refuse( string message )
        {
            if( allow )
            {
                monitor.Warn( $"{message}{Environment.NewLine}It is removed anyway (--allow-alive-versions)." );
                return true;
            }
            monitor.Error( $"{message}{Environment.NewLine}Use --allow-alive-versions to remove it anyway." );
            e.SetFailed();
            return false;
        }
    }
}
