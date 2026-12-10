using CK.Core;
using CKli.Core;
using CKli.ShallowSolution.Plugin;
using CKli.VersionTag.Plugin;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace CKli.HotZone.Plugin;

public sealed partial class HotZonePlugin
{
    /// <summary>
    /// A published version whose packages are still alive: they may need a fix, that can't be done once the
    /// repository has left the World.
    /// </summary>
    /// <param name="Version">The published version.</param>
    /// <param name="Packages">The alive packages that this version produced (its tombstones excluded).</param>
    /// <param name="IsCurrent">Whether this is the <see cref="VersionTagInfo.AliveStable"/> (it can't be deprecated).</param>
    public sealed record AliveVersion( SVersion Version, IReadOnlyList<string> Packages, bool IsCurrent );

    /// <summary>
    /// Gets the published versions of a repository whose packages are still alive: the published versions (not
    /// "local/" nor "building/", not "+fake") that are not deprecated and produced at least one package that is not
    /// a tombstone (see "ckli project retire"). The CI versions are alive like the others: they are published packages.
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
        var current = info.AliveStable;
        var result = new List<AliveVersion>();
        foreach( var tc in info.AllTagCommits
                               .Where( tc => !tc.IsFakeVersion
                                             && !tc.IsBuildingOrLocal
                                             && !tc.IsDeprecatedVersion )
                               .OrderByDescending( tc => tc.Version ) )
        {
            var produced = tc.BuildContentInfo?.Produced ?? [];
            if( produced.IsDefaultOrEmpty ) continue;
            var packages = RemoveTombstones( monitor, repo, tc, produced );
            if( packages.Count > 0 )
            {
                result.Add( new AliveVersion( tc.Version, packages, tc == current ) );
            }
        }
        return result;
    }

    // The packages of a release that are not tombstones. A tombstone is a project of the ".slnx" solution: a release
    // without it has none. When the solution can't be read, every package is kept (an error is logged).
    List<string> RemoveTombstones( IActivityMonitor monitor, Repo repo, TagCommit tc, ImmutableArray<string> produced )
    {
        var files = _shallowSolution.GetFiles( tc.Commit, useWorkingFolder: false );
        IReadOnlyList<GitSolutionContent.Project>? projects = null;
        if( files.GetFileInfo( new NormalizedPath( $"{repo.DisplayPath.LastPart}.slnx" ) ) != null )
        {
            projects = _shallowSolution.GetRequiredContent( monitor, repo, tc.Commit, useWorkingFolder: false )?.Projects.ToList();
        }
        return produced.Where( id => projects == null
                                     || !projects.Any( p => p.Name.Equals( id, StringComparison.OrdinalIgnoreCase )
                                                            && IsTombstoneFile( monitor, repo, files, p.Path, id ) ) )
                       .ToList();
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

        var lines = alive.Select( a => $"  v{a.Version}: {a.Packages.Concatenate()}{(a.IsCurrent ? " (current version)" : "")}" )
                         .Concatenate( Environment.NewLine );
        var current = alive.FirstOrDefault( a => a.IsCurrent );
        var advice = current != null
                        ? $"""
                          'v{current.Version}' is the current version: it can't be deprecated. Retire its projects ('ckli project retire'),
                          publish the tombstones, then deprecate the previous versions ('ckli version deprecate <version> --days <n>' in '{name}').
                          """
                        : $"Deprecate them first ('ckli version deprecate <version> --days <n>' in '{name}').";
        Refuse( $"""
                 {alive.Count} published version(s) of '{name}' are still alive: they may need a fix that can't be done once the repository is removed.
                 {lines}
                 {advice}
                 """ );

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
