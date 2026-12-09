using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.Core;
using LibGit2Sharp;
using System;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;
using LogLevel = CK.Core.LogLevel;

namespace CKli.Publish.Plugin;

/// <summary>
/// The outcome of the publication of a repository's release.
/// </summary>
enum PublishOutcome
{
    /// <summary>
    /// The packages are on every feed and the release is done: version tag, branch and hosted release.
    /// </summary>
    Published,

    /// <summary>
    /// The packages are on the open feeds only and nothing is released (no version tag, branch or hosted release):
    /// a feed is closed (see <see cref="PackageSender"/>) or an upstream is not released either. The version remains
    /// a "local/" one: the next publication pushes its packages again (the feeds that have them skip them).
    /// </summary>
    PackagesOnly,

    /// <summary>
    /// The publication failed.
    /// </summary>
    Failed
}

/// <summary>
/// Shared publishing mechanics for a single <see cref="Repo"/>'s release: pushes the version tag
/// (and an optional additional tag), the produced NuGet packages, creates and populates the hosted
/// release, and pushes the target Git branch.
/// <para>
/// Concrete publishers only differ in how the target Git branch (and its push ref specs) is
/// determined: <see cref="RoadmapPublisher"/> resolves it from the version through the World's branch
/// namespace, <see cref="FixPublisher"/> uses an explicit Fix Workflow branch.
/// </para>
/// </summary>
abstract class BasePublisher
{
    readonly PackageSender _packageSender;
    readonly ArtifactHandlerPlugin _artifactHandler;
    readonly string _rootBranchName;
    readonly bool _keepLocalReleaseAfterPublish;
    readonly DefaultBranchFailures _defaultBranchFailures;

    protected BasePublisher( PackageSender packageSender,
                             ArtifactHandlerPlugin artifactHandler,
                             string rootBranchName,
                             bool keepLocalReleaseAfterPublish,
                             DefaultBranchFailures defaultBranchFailures )
    {
        _packageSender = packageSender;
        _artifactHandler = artifactHandler;
        _rootBranchName = rootBranchName;
        _keepLocalReleaseAfterPublish = keepLocalReleaseAfterPublish;
        _defaultBranchFailures = defaultBranchFailures;
    }

    /// <summary>
    /// Gets the package sender (shared by the publishers of a publication).
    /// </summary>
    protected PackageSender PackageSender => _packageSender;

    /// <summary>
    /// Publishes a single repository's release once the target branch (and its push ref specs) and
    /// any additional tag to push have been resolved by the concrete publisher.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository to publish.</param>
    /// <param name="branchName">The Git branch to push.</param>
    /// <param name="baseBranchName">
    /// The base branch when <paramref name="branchName"/> is a "dev/" branch: a "dev/" branch never reaches the remote
    /// without its base, which is pushed along with it when the remote doesn't have it.
    /// </param>
    /// <param name="pushRefSpecs">Additional ref specs to push along with <paramref name="branchName"/>.</param>
    /// <param name="branchToRemove">
    /// An optional branch short name (without "refs/heads/") that must be removed from the
    /// remote (after the <paramref name="branchName"/> has been pushed).
    /// </param>
    /// <param name="version">The version to publish.</param>
    /// <param name="tag">The tag that carries the version.</param>
    /// <param name="extraTagToPush">An optional additional tag that must also be pushed to the remote.</param>
    /// <param name="content">The content (packages and asset files) to publish.</param>
    /// <param name="packagesOnly">
    /// True to only push the packages (to the open feeds) and not release anything: an upstream of this release is
    /// not released, so this one must not be either.
    /// </param>
    /// <param name="cancel">Cancellation token.</param>
    /// <returns>The outcome (errors are logged).</returns>
    protected async Task<PublishOutcome> PublishCoreAsync( IActivityMonitor monitor,
                                                           Repo repo,
                                                           string branchName,
                                                           string? baseBranchName,
                                                           ImmutableArray<string> pushRefSpecs,
                                                           string? branchToRemove,
                                                           SVersion version,
                                                           Tag tag,
                                                           Tag? extraTagToPush,
                                                           BuildContentInfo content,
                                                           bool packagesOnly,
                                                           CancellationToken cancel )
    {
        Throw.CheckArgument( branchToRemove == null || !branchToRemove.StartsWith( "refs/heads/", StringComparison.Ordinal ) );

        using var group = monitor.OpenInfo( $"Publishing '{repo.DisplayPath}' version '{version}'." );

        if( !repo.GitRepository.RepositoryKey.TryGetHostingInfo( monitor, out var hostingProvider, out var hostedRepoPath ) )
        {
            monitor.Error( $"Unable to resolve Git hosting provider for '{repo.DisplayPath}' ({repo.OriginUrl})." );
            return PublishOutcome.Failed;
        }

        if( !_artifactHandler.HasAllArtifacts( monitor, repo, version, content, out var assetsFolder ) )
        {
            return PublishOutcome.Failed;
        }

        GitRepository r = repo.GitRepository;
        var branch = r.GetBranch( monitor, branchName, missingLocalAndRemote: LogLevel.Error );
        if( branch == null )
        {
            return PublishOutcome.Failed;
        }

        if( content.Produced.Length > 0 )
        {
            using( monitor.OpenTrace( $"Pushing '{content.Produced.Concatenate( "', '" )}' packages." ) )
            {
                switch( await _packageSender.SendAsync( monitor, version, content.Produced, cancel ).ConfigureAwait( false ) )
                {
                    case SendResult.Failed: return PublishOutcome.Failed;
                    case SendResult.MissingFeeds: packagesOnly = true; break;
                }
            }
        }
        // A release is never done when a feed misses its packages (or the ones of an upstream): the version stays
        // a "local/" one, so that the next publication pushes them again.
        if( packagesOnly )
        {
            monitor.Info( $"'{repo.DisplayPath}/{version}' is not released: its packages are only on the open feeds." );
            return PublishOutcome.PackagesOnly;
        }

        // Enter the atomic phase: version tag (+ optional extra tag) -> push branch (with the deferred
        // ref specs) -> create draft release. To create a release, hosting providers (like GitHub) require
        // the tag to exist in the repository, so it's pushed first.
        //
        // The branch is pushed before the release is created: on the very first publication of a new
        // repository, the remote would otherwise hold nothing but tags, a state GitHub intermittently
        // reports as "Git Repository is empty." and that makes every release call fail. Pushing the branch
        // first doesn't publish anything more (the tag push already made the commit public), it only leaves
        // the branch pushed when the release cannot be created.
        bool isLocalVersion = version.IsLocal();
        Throw.DebugAssert( "We may be on an already published version.", isLocalVersion || !version.IsBuilding() );
        if( isLocalVersion )
        {
            r.Repository.Tags.Remove( tag.CanonicalName );
            tag = r.Repository.ApplyTag( $"v{version}", tag.Target.Sha, tag.Annotation.Tagger, content.ToString() );
        }
        string[] tagNames = extraTagToPush == null
                                ? [tag.CanonicalName]
                                : [tag.CanonicalName, extraTagToPush.CanonicalName];
        if( !r.PushTags( monitor, tagNames ) )
        {
            return PublishOutcome.Failed;
        }

        if( baseBranchName != null )
        {
            // The other clones would see an orphan "dev/" branch. The base branch exists locally: the BranchModel
            // recreates a missing one before anything is built (or its issue stops the build).
            var baseBranch = r.Repository.Branches[baseBranchName];
            Throw.CheckState( $"Branch '{baseBranchName}' of '{branchName}' must exist in '{repo.DisplayPath}'.", baseBranch != null );
            if( r.Repository.Branches[$"origin/{baseBranchName}"] == null )
            {
                monitor.Info( $"Branch '{baseBranchName}' is not on the remote: it is pushed with '{branchName}'." );
                if( !baseBranch.IsTracking )
                {
                    baseBranch = r.Repository.Branches.Update( baseBranch, u => { u.Remote = "origin"; u.UpstreamBranch = baseBranch.CanonicalName; } );
                }
                pushRefSpecs = pushRefSpecs.Add( $"{baseBranch.CanonicalName}:{baseBranch.CanonicalName}" );
            }
        }
        r.DeferredPushRefSpecs.AddRange( pushRefSpecs );
        if( !r.PushBranch( monitor, branch, autoCreateRemoteBranch: true ) )
        {
            // Compensate! Tries to remove the pushed version tag.
            UnpublishTag( monitor, tag, r, isLocalVersion );
            return PublishOutcome.Failed;
        }
        // 1 - Handle remote default branch (we want it to be the root "stable").
        // Once the branch is pushed, if it is the root one then ensures that it is the remote
        // repository's default one. 
        if( hostingProvider.HasDefaultBranch )
        {
            string? defaultBranchName = null;
            // Step 1 - SetDefaultBranchAsync
            if( branchName == _rootBranchName )
            {
                // The SetDefaultBranchAsync is idempotent: better call it directly than read the info then set (always one call).
                //
                // A failure doesn't fail the publication: the packages are already sent, the release is fine and
                // only the remote repository's presentation is not the one we want. Hosts also require more than
                // push rights to change it (GitHub requires administration rights on the repository): a token that
                // can publish but not administer must not turn every publication into a failure: the host's answer
                // is only traced and the repository is collected, a single warning reports them all at the end.
                if( !await hostingProvider.SetDefaultBranchAsync( monitor, hostedRepoPath, branchName, LogLevel.Trace, cancel ).ConfigureAwait( false ) )
                {
                    _defaultBranchFailures.Add( repo.DisplayPath, branchName );
                }
                else
                {
                    // The root "stable" is the default branch (or the provider has no default branch).
                    defaultBranchName = branchName;
                }
            }
            // Step 2 - If a branch must be removed, try to retrieve the remote Default branch and check
            // whether the branch to remove can actually be removed.
            if( branchToRemove != null )
            {
                if( defaultBranchName == null )
                {
                    var info = await hostingProvider.GetRepositoryInfoAsync( monitor, hostedRepoPath, mustExist: false, cancel ).ConfigureAwait( false );
                    if( info != null )
                    {
                        defaultBranchName = info.DefaultBranch;
                    }
                }
                if( defaultBranchName == null )
                {
                    monitor.Warn( $"Unable to retrieve the remote default branch name. Skipping branch '{branchToRemove}' deletion as it may be the default branch." );
                    branchToRemove = null;
                }
                else if( defaultBranchName == branchToRemove )
                {
                    monitor.Warn( $"Skipping deletion of branch '{defaultBranchName}' because it is the remote default branch." );
                    branchToRemove = null;
                }
            }
        }
        // 2 - Handle the branch to remove.
        if( branchToRemove != null )
        {
            if( !r.GetRemote( monitor, "origin", true, out var remote, out var creds )
                || !r.Push( monitor, remote, creds, [$":refs/heads/{branchToRemove}"] ) )
            {
                monitor.Trace( $"Leaving remote branch '{branchToRemove}' alive." );
            }  
        }

        var releaseId = await hostingProvider.CreateDraftReleaseAsync( monitor, hostedRepoPath, tag.FriendlyName, cancel ).ConfigureAwait( false );
        if( releaseId == null )
        {
            // Compensate! Tries to remove the pushed version tag. The pushed branch is kept: the commit is
            // public since the tag has been pushed, unpushing the branch would gain nothing.
            UnpublishTag( monitor, tag, r, isLocalVersion );
            return PublishOutcome.Failed;
        }

        if( !assetsFolder.IsEmptyPath && !await hostingProvider.AddReleaseAssetsAsync( monitor, hostedRepoPath, releaseId, assetsFolder, cancel ).ConfigureAwait( false ) )
        {
            // Compensate! Tries to remove the pushed version tag and deletes the draft release.
            await DeleteDraftAsync( monitor, tag, hostingProvider, hostedRepoPath, r, releaseId, isLocalVersion, cancel ).ConfigureAwait( false );
            return PublishOutcome.Failed;
        }

        if( !await hostingProvider.FinalizeReleaseAsync( monitor, hostedRepoPath, releaseId, cancel ).ConfigureAwait( false ) )
        {
            // Compensate! Tries to remove the pushed version tag and deletes the draft release.
            await DeleteDraftAsync( monitor, tag, hostingProvider, hostedRepoPath, r, releaseId, isLocalVersion, cancel ).ConfigureAwait( false );
            return PublishOutcome.Failed;
        }

        // Housekeeping: the local release is useless now that the packages are published, unless
        // PublishPlugin.KeepLocalReleaseAfterPublish asks to keep it (test harnesses do, so that the
        // version a build has produced remains available to the following commands).
        if( !_keepLocalReleaseAfterPublish )
        {
            // If the cleanup fails, we still consider this release done.
            _artifactHandler.DestroyLocalRelease( monitor, repo, version, content, removeFromNuGetGlobalCache: false );
        }
        monitor.Info( ScreenType.ScreenTag, $"Published {content.Produced.Length} packages of '{repo.DisplayPath}/{version}'." );
        return PublishOutcome.Published;
    }

    static void UnpublishTag( IActivityMonitor monitor, Tag tag, GitRepository r, bool wasLocalVersion )
    {
        if( wasLocalVersion )
        {
            bool success;
            Exception? ex = null;
            try
            {
                // Exact inverse of the promotion above (Tags.Remove of the "local/" then ApplyTag of the
                // version): the LOCAL version tag must be removed too, not only the remote one. Forgetting
                // it leaves the repository with BOTH "v{version}" and "local/v{version}" on the same commit,
                // a state that claims the version is published when it is not.
                // Capture the annotation before removing the ref: the tag object is only reachable through
                // it until the ref is recreated.
                var sha = tag.Target.Sha;
                var tagger = tag.Annotation.Tagger;
                var message = tag.Annotation.Message;
                success = r.DeleteRemoteTags( monitor, [tag.CanonicalName] );
                r.Repository.Tags.Remove( tag.CanonicalName );
                r.Repository.ApplyTag( $"local/{tag.FriendlyName}", sha, tagger, message );
            }
            catch( Exception e )
            {
                ex = e;
                success = false;
            }
            if( !success )
            {
                monitor.Error( $"""
                    Error while compensating the previous error.
                    The tag '{tag.CanonicalName}' must be deleted (locally AND on the remote) and must be
                    recreated locally with a 'local/' prefix: 'local/{tag.FriendlyName}'.
                    """, ex );
            }
        }
    }

    static Task DeleteDraftAsync( IActivityMonitor monitor, Tag tag, GitHostingProvider hostingProvider, NormalizedPath hostedRepoPath, GitRepository r, string releaseId, bool wasLocalVersion, CancellationToken cancel )
    {
        UnpublishTag( monitor, tag, r, wasLocalVersion );
        return hostingProvider.DeleteReleaseAsync( monitor, hostedRepoPath, releaseId, cancel );
    }
}
