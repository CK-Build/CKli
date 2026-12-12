using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CKli.VersionTag.Plugin;

public sealed partial class VersionTagPlugin
{
    /// <summary>
    /// Cleans the expired deprecations of the World.
    /// </summary>
    [Description( """
        [World] Applies the deprecation policy of the World (the "Keep*" attributes of the VersionTag plugin), unless --no-policy,
        then cleans the expired deprecations of the World: their packages are deleted from the World's NuGet feeds (the ones that
        could have received them) and from the NuGet global cache; when the whole release has expired, its local artifacts
        and its release on the Git provider are deleted too. The "+deprecated" tag then records the cleanup ("Cleaned:"):
        the packages are dead. A failure leaves the deprecation expiring: run the command again.
        """ )]
    [CommandPath( "version cleanup" )]
    public async Task<bool> VersionCleanup( IActivityMonitor monitor,
                                            CKliEnv context,
                                            [Description( "Displays what would be deprecated and cleaned without doing it." )]
                                            [OptionName( "--dry-run,-d" )]
                                            bool dryRun = false,
                                            [Description( "Doesn't apply the deprecation policy: only cleans the expired deprecations." )]
                                            bool noPolicy = false )
    {
        if( !TryGetAllWithoutIssue( monitor, out var allInfos ) )
        {
            return false;
        }
        if( !noPolicy && !await ApplyDeprecationPolicyAsync( monitor, context, allInfos, filter: null, dryRun ).ConfigureAwait( false ) )
        {
            return false;
        }
        var releases = allInfos.SelectMany( i => i.AllTagCommits )
                               .Where( tc => tc.DeprecatedInfo != null && tc.DeprecatedInfo.Entries.Any( e => e.IsExpiring ) );
        return await CleanupAsync( monitor, context, releases, dryRun, raiseEvent: true ).ConfigureAwait( false );
    }

    /// <summary>
    /// Cleans the expired deprecations of the repositories after a publication on <paramref name="branch"/>: only the
    /// releases of this branch (see <see cref="BranchModel.Plugin.BranchName.Match(SVersion)"/>), or all of them for a
    /// stable branch. Never fails: a failure is a warning, the next cleanup retries.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The CKli context.</param>
    /// <param name="published">The published repositories and their published version.</param>
    /// <param name="branch">The published branch.</param>
    /// <returns>The awaitable.</returns>
    public async Task CleanupAfterPublishAsync( IActivityMonitor monitor,
                                                CKliEnv context,
                                                IReadOnlyDictionary<Repo, SVersion> published,
                                                BranchModel.Plugin.BranchName branch )
    {
        var repos = published.Keys;
        bool isStable = branch.VersionKind == CSVersionKind.Stable;
        var infos = repos.Distinct().Select( r => Get( monitor, r ) ).ToList();
        try
        {
            if( !await ApplyDeprecationPolicyAsync( monitor, context, infos, isStable ? null : branch.Match, dryRun: false, published ).ConfigureAwait( false ) )
            {
                monitor.Warn( ScreenType.ScreenTag, "The publication succeeded but the deprecation policy failed: run 'ckli version cleanup'." );
            }
        }
        catch( Exception ex )
        {
            monitor.Warn( "While applying the deprecation policy.", ex );
        }
        var releases = infos.SelectMany( i => i.AllTagCommits )
                            .Where( tc => tc.DeprecatedInfo != null
                                          && tc.DeprecatedInfo.Entries.Any( e => e.IsExpiring )
                                          && (isStable || branch.Match( tc.IsFakeVersion ? tc.CI0Version! : tc.Version )) )
                            .ToList();
        if( releases.Count == 0 ) return;
        using( monitor.OpenInfo( $"Cleaning {releases.Count} expired deprecation(s) after the publication of '{branch.Name}'." ) )
        {
            bool success;
            try
            {
                success = await CleanupAsync( monitor, context, releases, dryRun: false, raiseEvent: true ).ConfigureAwait( false );
            }
            catch( Exception ex )
            {
                monitor.Warn( "While cleaning the expired deprecations.", ex );
                success = false;
            }
            if( !success )
            {
                monitor.Warn( ScreenType.ScreenTag, "The publication succeeded but some expired deprecations have not been cleaned: run 'ckli version cleanup'." );
            }
        }
    }

    /// <summary>
    /// Cleans the expiring entries of the releases. Idempotent: a release that fails to be cleaned stays expiring.
    /// </summary>
    async Task<bool> CleanupAsync( IActivityMonitor monitor,
                                   CKliEnv context,
                                   IEnumerable<TagCommit> releases,
                                   bool dryRun,
                                   bool raiseEvent )
    {
        var todo = releases.Where( tc => tc.DeprecatedInfo != null && tc.DeprecatedInfo.Entries.Any( e => e.IsExpiring ) ).ToList();
        if( todo.Count == 0 )
        {
            monitor.Info( ScreenType.ScreenTag, "No expired deprecation to clean." );
            return true;
        }
        if( !_artifactHandlerPlugin.GetConfiguredNuGetFeeds( monitor, out var feeds ) )
        {
            return false;
        }
        var clients = new Dictionary<NuGetFeed, NuGetFeedClient?>();
        var today = DateOnly.FromDateTime( DateTime.UtcNow );
        var cleaned = new List<TagCommit>();
        // The releases left expiring: because a feed refuses more deletions for now, or because of an error.
        var leftThrottled = new List<string>();
        var leftFailed = new List<string>();
        bool success = true;
        foreach( var tc in todo )
        {
            var info = tc.DeprecatedInfo!;
            var repo = tc.Repo;
            var names = GetPublishedNames( tc );
            var packages = info.ContentInfo.Produced.Where( id => info.IsExpiring( id ) ).ToList();
            // The regular tags are removed (and the local artifacts and the provider release deleted) once the
            // whole release has expired.
            bool wholeRelease = info.HasExpired;
            var what = $"'{repo.DisplayPath}/v{names[0]}'";
            if( dryRun )
            {
                monitor.Info( ScreenType.ScreenTag, $"""
                    Would clean {what}: {packages.Concatenate()}{(wholeRelease ? " (the whole release)" : "")}.
                    """ );
                continue;
            }
            using var _ = monitor.OpenInfo( $"Cleaning {what}: {packages.Concatenate()}." );
            bool ok = true;
            bool throttled = false;
            var kept = new List<string>();
            // The feeds the packages are not on anymore: the one line on the screen names them.
            var removedFrom = new List<string>();
            foreach( var f in feeds )
            {
                var forFeed = names.Where( v => f.CanPush( v.VersionKind, v.IsCI ) ).ToList();
                if( forFeed.Count == 0 ) continue;
                if( f.IsImmutable )
                {
                    monitor.Trace( $"Feed '{f.Name}' is immutable: its packages are kept." );
                    kept.Add( f.Name );
                    continue;
                }
                if( !clients.TryGetValue( f, out var client ) )
                {
                    clients[f] = client = f.CreatePushClient( monitor, context.SecretsStore );
                }
                if( client == null )
                {
                    monitor.Error( $"Unable to delete from feed '{f.Name}': its credentials can't be resolved." );
                    ok = false;
                    continue;
                }
                bool feedOk = true;
                foreach( var id in packages )
                {
                    foreach( var v in forFeed )
                    {
                        // Deleting is idempotent: a package that is not on the feed is not a failure.
                        switch( await client.TryDeleteAsync( monitor, id, v ).ConfigureAwait( false ) )
                        {
                            case NuGetDeleteResult.Throttled: throttled = true; feedOk = false; break;
                            case NuGetDeleteResult.Failed: ok = false; feedOk = false; break;
                        }
                    }
                }
                if( feedOk ) removedFrom.Add( f.Name );
            }
            foreach( var id in packages )
            {
                foreach( var v in names ) ok &= NuGetHelper.Cache.RemovePackage( monitor, id, v );
            }
            if( wholeRelease )
            {
                foreach( var v in names )
                {
                    ok &= _artifactHandlerPlugin.DestroyLocalRelease( monitor, repo, v, info.ContentInfo, removeFromNuGetGlobalCache: false );
                    if( !await DeleteProviderReleaseAsync( monitor, repo, v ).ConfigureAwait( false ) )
                    {
                        kept.Add( $"release v{v}" );
                    }
                }
            }
            if( !ok )
            {
                monitor.Error( $"{what} has not been cleaned: it stays expiring. Run 'ckli version cleanup' again." );
                leftFailed.Add( what );
                success = false;
                continue;
            }
            if( throttled )
            {
                monitor.Warn( ScreenType.ScreenTag, $"{what} has not been cleaned: a feed refuses more deletions for now. It stays expiring." );
                leftThrottled.Add( what );
                success = false;
                continue;
            }
            var newInfo = new DeprecatedTagInfo( info.ContentInfo,
                                                 info.Entries.Select( e => e.IsExpiring ? e.WithCleaned( today, [.. kept] ) : e ).ToImmutableArray() );
            if( !WriteDeprecatedTag( monitor, tc, newInfo ) )
            {
                success = false;
                continue;
            }
            var removed = removedFrom.Count > 0 ? $": package(s) {packages.Concatenate()} removed from {removedFrom.Concatenate()}" : "";
            monitor.Info( ScreenType.ScreenTag, $"Cleaned {what}{removed}{(kept.Count > 0 ? $" (kept: {kept.Concatenate()})" : "")}." );
            cleaned.Add( tc );
        }
        bool pushed = true;
        foreach( var r in cleaned.Select( tc => tc.Repo ).Distinct() )
        {
            pushed &= r.GitRepository.PushTags( monitor, [] );
        }
        success &= pushed;
        DisplayCleanupSummary( monitor, cleaned.Count, leftThrottled, leftFailed, clients, pushed );
        if( cleaned.Count == 0 ) return success;
        if( raiseEvent )
        {
            // The packages left the feeds: whatever mirrors them (the published profiles) is updated.
            var releaseDatabase = EnsureDatabase( monitor );
            if( releaseDatabase == null ) return false;
            foreach( var tc in cleaned )
            {
                var info = tc.DeprecatedInfo!;
                var entry = info.Entries.First( e => e.IsDead );
                var packages = info.HasExpired ? ImmutableArray<string>.Empty : info.ContentInfo.Produced.Where( info.IsDead ).ToImmutableArray();
                var release = releaseDatabase.GetReleaseInfo( monitor, tc, ci0version: tc.IsFakeVersion );
                var e = new VersionDeprecatedEventArgs( monitor, context, World, entry, [(release, packages)] );
                success &= await _versionDeprecated.SafeRaiseAsync( monitor, e ).ConfigureAwait( false );
            }
        }
        return success;
    }

    // The published names of a release: its version (unless it is a "+fake", published under its "--ci.0"
    // name only) and its "--ci.0".
    static List<SVersion> GetPublishedNames( TagCommit tc )
    {
        var names = new List<SVersion>();
        if( !tc.IsFakeVersion ) names.Add( tc.Version.SetBuildMetaData( null ) );
        if( tc.CI0Version != null ) names.Add( tc.CI0Version );
        return names;
    }

    static void DisplayCleanupSummary( IActivityMonitor monitor,
                                       int cleanedCount,
                                       List<string> leftThrottled,
                                       List<string> leftFailed,
                                       Dictionary<NuGetFeed, NuGetFeedClient?> clients,
                                       bool pushed )
    {
        var b = new StringBuilder();
        b.Append( $"Cleanup: {cleanedCount} release(s) cleaned" );
        int left = leftThrottled.Count + leftFailed.Count;
        b.Append( left == 0 ? "." : $", {left} left expiring:" );
        if( leftThrottled.Count > 0 )
        {
            var throttledFeeds = clients.Where( kv => kv.Value != null && kv.Value.IsThrottled ).Select( kv => kv.Key.Name );
            b.AppendLine().Append( $"  - {leftThrottled.Count} because '{throttledFeeds.Concatenate( "', '" )}' refuses more deletions for now: run 'ckli version cleanup' again later (the feed limits the deletions per hour)." );
        }
        if( leftFailed.Count > 0 )
        {
            b.AppendLine().Append( $"  - {leftFailed.Count} because of errors (see above): {leftFailed.Take( 5 ).Concatenate()}{(leftFailed.Count > 5 ? ", ..." : "")}." )
             .AppendLine().Append( "    Fix them, then run 'ckli version cleanup' again." );
        }
        if( !pushed )
        {
            b.AppendLine().Append( "The tags of the cleaned releases have not all been pushed: 'ckli push' pushes them." );
        }
        if( left > 0 || !pushed ) monitor.Warn( ScreenType.ScreenTag, b.ToString() );
        else monitor.Info( ScreenType.ScreenTag, b.ToString() );
    }

    // Deletes the release of the version on the Git provider of the repository. False when it can't be deleted
    // (an error has been logged): it is kept.
    static async Task<bool> DeleteProviderReleaseAsync( IActivityMonitor monitor, Repo repo, SVersion version )
    {
        if( !repo.GitRepository.RepositoryKey.TryGetHostingInfo( monitor, out var provider, out var hostedRepoPath ) )
        {
            return false;
        }
        for( int page = 1; ; ++page )
        {
            var list = await provider.GetReleaseListAsync( monitor, hostedRepoPath, page ).ConfigureAwait( false );
            if( list == null ) return false;
            var found = list.FirstOrDefault( r => r.Version == version );
            if( found != null )
            {
                return await provider.DeleteReleaseAsync( monitor, hostedRepoPath, found.ReleaseId ).ConfigureAwait( false );
            }
            if( list.Count < 100 ) return true;
        }
    }
}
