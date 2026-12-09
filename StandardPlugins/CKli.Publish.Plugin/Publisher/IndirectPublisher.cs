using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.VersionTag.Plugin;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.Publish.Plugin;

/// <summary>
/// Publisher of the <see cref="PublishedProfile.RequiredPublications"/>: the "local/" releases that a roadmap's
/// publication depends on but that live on another branch (<see cref="PublishableStatus.IndirectPublishRequired"/>).
/// The target Git branch is resolved from the version through the World's <see cref="BranchNamespace"/>, exactly as
/// <see cref="RoadmapPublisher"/> does.
/// <para>
/// Unlike <see cref="RoadmapPublisher"/>, no branch integration applies: only the packages and the version tag are
/// pushed. These releases belong to a branch that the current operation is not working on, so removing its remote
/// "dev/" branch or pushing its main line would be a side effect nobody asked for.
/// </para>
/// </summary>
sealed class IndirectPublisher : BasePublisher
{
    readonly BranchNamespace _branches;

    public IndirectPublisher( PackageSender packageSender,
                              ArtifactHandlerPlugin artifactHandler,
                              BranchModelPlugin branchModel,
                              bool keepLocalReleaseAfterPublish,
                              DefaultBranchFailures defaultBranchFailures )
        : base( packageSender, artifactHandler, branchModel.BranchNamespace.Root.Name, keepLocalReleaseAfterPublish, defaultBranchFailures )
    {
        _branches = branchModel.BranchNamespace;
    }

    /// <summary>
    /// Publishes a "local/" release on the branch that owns its version.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="release">The release to publish.</param>
    /// <param name="cancellation">Cancellation token.</param>
    /// <returns>True on success, false on error (logged): a feed that misses the packages is an error.</returns>
    public async Task<bool> PublishAsync( IActivityMonitor monitor, RepoReleaseInfo release, CancellationToken cancellation )
    {
        Throw.CheckArgument( release.Version.IsLocal() );

        var branch = _branches.FindRequired( monitor, release.Version );
        if( branch == null ) return false;

        bool isCI = release.Version.IsCI;
        return await PublishCoreAsync( monitor,
                                       release.Repo,
                                       isCI ? branch.DevName : branch.Name,
                                       isCI ? branch.Name : null,
                                       ImmutableArray<string>.Empty,
                                       null,
                                       release.Version,
                                       release.TagCommit.Tag,
                                       null,
                                       release.Content,
                                       packagesOnly: false,
                                       cancellation ).ConfigureAwait( false ) == PublishOutcome.Published;
    }
}
