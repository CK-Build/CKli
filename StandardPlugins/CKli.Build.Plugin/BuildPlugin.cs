using CK.Core;
using CK.PerfectEvent;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Core;
using CKli.HotZone.Plugin;
using CKli.ShallowSolution.Plugin;
using CKli.VersionTag.Plugin;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.Build.Plugin;

/// <summary>
/// Plugin that implements the build commands.
/// </summary>
[CommandNamespace( "deps",
    """
    Aligns what the World consumes, where "build" propagates what it produces: the external package
    references of its repositories are moved onto the versions its World References publish.
    """,
    Summary = "Aligns the external dependencies of the World.",
    HelpUrl = "https://github.com/CK-Build/CKli/blob/stable/StandardPlugins/CKli.Build.Plugin/README.md#deps-update-aligning-the-external-dependencies" )]
[CommandNamespace( "fix",
    """
    Builds and publishes a Fix Workflow: "fix build" produces "local/" versions in your own feed,
    "fix publish" the real ones. There is no CI fix build in between.
    """,
    Summary = "Builds and publishes a Fix Workflow.",
    HelpUrl = "https://github.com/CK-Build/CKli/blob/stable/StandardPlugins/CKli.Build.Plugin/README.md#fix-build--fix-publish-the-fix-workflow" )]
[CommandNamespace( "maintenance",
    "Rebuilds versions that have already been released.",
    HelpUrl = "https://github.com/CK-Build/CKli/blob/stable/StandardPlugins/CKli.Build.Plugin/README.md#a-note-on-rebuildoldasyncrebuildversionasync" )]
[CommandNamespace( "maintenance rebuild",
    """
    Reproduces a released version on its own commit: the version is rebuilt as it was, never
    incremented. Useful to check that an old release still builds with the current tooling.
    """,
    Summary = "Reproduces a released version on its own commit.",
    HelpUrl = "https://github.com/CK-Build/CKli/blob/stable/StandardPlugins/CKli.Build.Plugin/README.md#a-note-on-rebuildoldasyncrebuildversionasync" )]
public sealed partial class BuildPlugin : PrimaryPluginBase
{
    const string _dBranch = "Specify the branch to consider. By default, the current head is considered when in a Repo.";
    const string _oBranch = "--branch,-b";
    const string _dMaxDoP = "Maximal Degree of Parallelism of the builds and of the publications. Defaults to 4.";
    const string _dRegular = "Build regular exploratory, prerelease or stable versions instead of CI versions.";
    const string _oRegular = "--regular";
    const string _dCIForce = "Build a ci.0 version when a released version is already available on the commit (a ci.1 from another branch's version).";
    const string _oCIForce = "--ci.0";
    const string _dSkipTests = "Don't run tests even if they have never locally run on the commit.";
    const string _dForceTests = "Run tests even if they have already run successfully on the commit.";
    const string _dWithTests = """
                               Also run the tests of the repositories that are not built when they have never run on their
                               current commit (with '--force-tests', the tests of all of them run).
                               """;
    const string _dDryRun = "Only display the build roadmap.";
    const string _oDryRun = "--dry-run,-d";
    const string _dBuildImpacts = """
                                  What to do with the files that a build creates, modifies or deletes (they fail the build by default):
                                  'commit' amends them to the built commit and builds it again, 'discard' erases them.
                                  """;
    const string _oBuildImpacts = "--build-impacts";
    const string _oFocus = "--focus";
    const string _oContinue = "--continue";
    const string _dWithAssets = """
        Runs the "Deployment/GenerateAssets.cs" scripts (skipped by default): without values, every asset is
        generated, otherwise the values are given to the scripts after the version. A version built without them
        (or with other values) is built again.
        """;
    const string _oWithAssets = "--with-assets";

    readonly VersionTagPlugin _versionTag;
    readonly BranchModelPlugin _branchModel;
    readonly HotZonePlugin _hotZone;

    internal HotZonePlugin HotZone => _hotZone;
    readonly RepositoryBuilderPlugin _repoBuilder;
    readonly ArtifactHandlerPlugin _artifactHandler;
    readonly ShallowSolutionPlugin _solutionPlugin;
    readonly PerfectEventSender<RoadmapBuildingEventArgs> _onRoadmapBuilding;
    readonly PerfectEventSender<RoadmapBuildEventArgs> _onRoadmapBuild;
    readonly PerfectEventSender<FixBuildEventArgs> _onFixBuild;
    GitRepository.DistributedLock.Lease? _publishLease;

    static BuilderFunction _builderFunction = RealBuildAsync;

    /// <summary>
    /// Sets the builder function that will be used by this plugin.
    /// <para>
    /// This is mainly for tests, to inject a fake builder (when possible).
    /// </para>
    /// <para>
    /// Note that the "real", default builder function simply checks out the build commit before
    /// calling <see cref="RepoBuilder.BuildAsync(IActivityMonitor, CKliEnv, CommitBuildInfo, bool, CancellationToken)"/>
    /// and restores the repository's working folder to where it was before the build.
    /// </para>
    /// </summary>
    /// <param name="builder">The function or null to use the default implementation.</param>
    /// <returns>The previous builder. Can be used to chain the calls up to the "real", default builder function.</returns>
    public static BuilderFunction SetBuilderFunction( BuilderFunction? builder )
    {
        var previous = _builderFunction;
        _builderFunction = builder ?? RealBuildAsync;
        return previous;
    }

    /// <summary>
    /// Initializes a new BuildPlugin.
    /// </summary>
    /// <param name="primaryContext">The CKli plugin context.</param>
    /// <param name="versionTags">The version tag plugin.</param>
    /// <param name="branchModel">The branch model plugin.</param>
    /// <param name="hotZone">The hot zone plugin.</param>
    /// <param name="repoBuilder">The repo builder plugin.</param>
    /// <param name="artifactHandler">The artifact handler plugin.</param>
    /// <param name="solutionPlugin">The shallow solution plugin.</param>
    public BuildPlugin( PrimaryPluginContext primaryContext,
                        VersionTagPlugin versionTags,
                        BranchModelPlugin branchModel,
                        HotZonePlugin hotZone,
                        RepositoryBuilderPlugin repoBuilder,
                        ArtifactHandlerPlugin artifactHandler,
                        ShallowSolutionPlugin solutionPlugin )
        : base( primaryContext )
    {
        _versionTag = versionTags;
        _branchModel = branchModel;
        _hotZone = hotZone;
        _repoBuilder = repoBuilder;
        _artifactHandler = artifactHandler;
        _solutionPlugin = solutionPlugin;
        World.Events.Issue += IssueRequested;
        _onRoadmapBuilding = new PerfectEventSender<RoadmapBuildingEventArgs>();
        _onRoadmapBuild = new PerfectEventSender<RoadmapBuildEventArgs>();
        _onFixBuild = new PerfectEventSender<FixBuildEventArgs>();
    }

    /// <summary>
    /// Raised when a <see cref="Roadmap"/> is about to be built, before any build (and before a regular build
    /// integrates the "dev/" branches). A listener that calls <see cref="BuildBaseEventArgs.SetFailed()"/> stops the
    /// command: nothing is built. Not raised when <see cref="Roadmap.DryRun"/> is true.
    /// </summary>
    public PerfectEvent<RoadmapBuildingEventArgs> OnRoadmapBuilding => _onRoadmapBuilding.PerfectEvent;

    /// <summary>
    /// Raised whenever a <see cref="Roadmap"/> has been successfully built or when <see cref="Roadmap.DryRun"/> is true (no real build must be done).
    /// <para>
    /// Note that <see cref="Roadmap.SolutionBuildCount"/> can be 0 (everything was already built and locally available).
    /// </para>
    /// <para>
    /// A "--focus" build raises it when it stops after the successful builds of the pivots and their upstreams
    /// (<see cref="Roadmap.IsStoppedAfterFocus"/>): the other solutions that must build have not been built (their
    /// <see cref="Roadmap.BuildInfo.BuildResult"/> is null). Such a roadmap is never published.
    /// </para>
    /// </summary>
    public PerfectEvent<RoadmapBuildEventArgs> OnRoadmapBuild => _onRoadmapBuild.PerfectEvent;

    /// <summary>
    /// Raised whenever a fix has been successfully built.
    /// </summary>
    public PerfectEvent<FixBuildEventArgs> OnFixBuild => _onFixBuild.PerfectEvent;

    /// <summary>
    /// The name of the World lock that every publishing command takes: this is the very lock that
    /// <c>ckli world lock publish</c> acquires, so a developer can reserve the publication before starting
    /// and <c>ckli world unlock publish</c> is what frees one that a crash left behind.
    /// <para>
    /// This is <see cref="World.PublishLockName"/>: "ckli world lts create" takes it too.
    /// </para>
    /// </summary>
    public const string PublishLockName = World.PublishLockName;

    /// <summary>
    /// The lease duration of <see cref="PublishLockName"/>.
    /// <para>
    /// This is not a budget for the publication - a publication takes as long as its builds take, and the lease
    /// is renewed while they run (see <see cref="GitRepository.DistributedLock.Lease.KeepAlive"/> and
    /// <see cref="GitRepository.DistributedLock.Lease.KeepAliveWhileAsync"/>). It answers the only question a
    /// lease duration can answer: how long a client that crashed - or that was killed between two renewals -
    /// keeps the rest of the team from publishing.
    /// </para>
    /// </summary>
    public static readonly TimeSpan PublishLeaseDuration = TimeSpan.FromMinutes( 15 );

    /// <summary>
    /// Gets the lease of the <see cref="PublishLockName"/> lock while a publishing command runs, null otherwise
    /// (including during a <c>--dry-run</c>, which publishes nothing and must not hold a lock the team shares).
    /// <para>
    /// This is how the roadmap execution and the Publish plugin reach the lease: the lock belongs to the running
    /// command rather than to the roadmap it happens to have computed.
    /// </para>
    /// </summary>
    public GitRepository.DistributedLock.Lease? PublishLease => _publishLease;

    /// <summary>
    /// Runs <paramref name="work"/> while holding the <see cref="PublishLockName"/> lock of the current World.
    /// <para>
    /// The lock covers the WHOLE command, not only the publication step: the roadmap decides which versions are
    /// produced from what the remotes currently carry, so a lock taken after that decision would protect a
    /// decision already made on state somebody else has moved.
    /// </para>
    /// <para>
    /// A lease of this same clone - a reservation taken by <c>ckli world lock publish</c>, or one left behind by
    /// a previous run - is renewed rather than reported as held, and the lock is released when the command ends
    /// whichever way it was obtained: the publication it was reserving is over.
    /// </para>
    /// </summary>
    async Task<bool> UnderPublishLockAsync( IActivityMonitor monitor, bool dryRun, Func<Task<bool>> work )
    {
        // A publication works on the remote state: the Stack (where its profile is written) and the repositories
        // are pulled once the lock is held, so that nobody can move them between the pull and the publication.
        // Any conflict fails the publication: it never leaves a merge in progress behind it.
        async Task<bool> PullAsync( IActivityMonitor monitor )
        {
            var repos = World.GetAllDefinedRepo( monitor );
            if( repos != null
                && await World.PullStackAsync( monitor ).ConfigureAwait( false )
                && await World.PullAsync( monitor, repos ).ConfigureAwait( false ) )
            {
                return true;
            }
            monitor.Error( "A publication starts from the remote state of the World and it could not be pulled (see above). Run 'ckli pull --branch <branch>' to handle it (a merge that conflicts is left in progress on that branch), then publish again." );
            return false;
        }

        // A --dry-run only displays what would happen: it publishes nothing, so making the team wait for it
        // would be a lock protecting nothing. It pulls like the real publication so that its verdict is the same.
        if( dryRun ) return await PullAsync( monitor ).ConfigureAwait( false ) && await work().ConfigureAwait( false );

        var lockName = $"{World.Name.FullName}-{PublishLockName}";
        if( !World.StackRepository.GetLock( monitor, lockName, out var theLock ) )
        {
            return false;
        }
        var result = theLock.AcquireOrRenew( monitor, PublishLeaseDuration, out var lease, out var holder );
        if( result != GitRepository.DistributedLock.AcquireResult.Acquired )
        {
            if( result == GitRepository.DistributedLock.AcquireResult.Held )
            {
                Throw.DebugAssert( holder != null );
                var remaining = holder.ExpiresAt - DateTimeOffset.UtcNow;
                if( remaining < TimeSpan.Zero ) remaining = TimeSpan.Zero;
                monitor.Error( $"""
                    Unable to publish: '{theLock.LockReference}' is held by
                    {holder.OwnerId}
                    since {holder.AcquiredAt:u}. Unless its holder renews it, it frees itself
                    on {holder.ExpiresAt:u} (in {remaining:hh\:mm\:ss}).
                    Publishing is serialized across the developers of the Stack: wait for it, or ask the holder
                    to run "ckli world unlock {PublishLockName}".
                    """ );
            }
            return false;
        }
        Throw.DebugAssert( lease != null );
        monitor.Info( $"Holding '{theLock.LockReference}' until {lease.ExpiresAt:u} ({PublishLeaseDuration.TotalMinutes:0} minutes, renewed while working)." );
        _publishLease = lease;
        try
        {
            return await PullAsync( monitor ).ConfigureAwait( false ) && await work().ConfigureAwait( false );
        }
        finally
        {
            _publishLease = null;
            // Release refuses to delete a reference that is no longer ours, so a lost lease leaves the winner's
            // lock alone. Dispose is the "forgot to release" warning: it stays silent on a lost lease.
            lease.Release( monitor );
            lease.Dispose();
        }
    }

    /// <summary>
    /// Core build command. Upstream repositories are not involved: dependencies are not upgraded.
    /// </summary>
    /// <param name="monitor"></param>
    /// <param name="context"></param>
    /// <param name="branch"></param>
    /// <param name="maxDop"></param>
    /// <param name="regular"></param>
    /// <param name="ciForce"></param>
    /// <param name="skipTests"></param>
    /// <param name="forceTests"></param>
    /// <param name="withTests"></param>
    /// <param name="dryRun"></param>
    /// <param name="all"></param>
    /// <param name="focus"></param>
    /// <param name="continueOnSuccess"></param>
    /// <returns></returns>
    [Description( "[Folders] Build-Test-Package and propagates packages from the current repositories to their consumers, keeping them local.",
                  Summary = "[Folders] Build-Test-Package, keeping the produced packages local." )]
    [CommandPath( "build" )]
    public Task<bool> BuildAsync( IActivityMonitor monitor,
                                  CKliEnv context,
                                  [Description( _dBranch )]
                                  [OptionName( _oBranch )]
                                  string? branch = null,
                                  [Description( _dMaxDoP )]
                                  string? maxDop = null,
                                  [Description( _dBuildImpacts )]
                                  [OptionName( _oBuildImpacts )]
                                  string? buildImpacts = null,
                                  [Description( _dWithAssets )]
                                  [OptionName( _oWithAssets )]
                                  string[]? withAssets = null,
                                  [Description( _dRegular )]
                                  [OptionName( _oRegular )]
                                  bool regular = false,
                                  [Description( _dCIForce )]
                                  [OptionName(_oCIForce)]
                                  bool ciForce = false,
                                  [Description( _dSkipTests )]
                                  bool skipTests = false,
                                  [Description( _dForceTests )]
                                  bool forceTests = false,
                                  [Description( _dWithTests )]
                                  bool withTests = false,
                                  [Description( _dDryRun )]
                                  [OptionName(_oDryRun)]
                                  bool dryRun = false,
                                  [Description( "Build all the Repos, not only the current repositories and their consumers." )]
                                  bool all = false,
                                  [Description( """
                                                Focus on the current repositories: their upstreams that need a build are built too
                                                (they are skipped otherwise), they are built before any other repository and the
                                                build stops once they are built (or at the first failure): their consumers are
                                                not built. CI only: incompatible with '--regular'.
                                                """ )]
                                  [OptionName( _oFocus )]
                                  bool focus = false,
                                  [Description( """
                                                With '--focus', once the current repositories and their upstreams are successfully
                                                built, goes on with the other builds (still stopping at the first failure).
                                                """ )]
                                  [OptionName( _oContinue )]
                                  bool continueOnSuccess = false,
                                  [Description( JsonScreen.FlagDescription )]
                                  bool json = false )
    {
        if( !context.CheckJsonFlag( monitor, json, out _ )
            || !CheckRegularAndCIForce( monitor, regular, ciForce )
            || !ParseBuildImpacts( monitor, buildImpacts, out var vBuildImpacts )
            || !ParseWithAssets( monitor, withAssets, out var vWithAssets ) )
        {
            return Task.FromResult( false );
        }
        if( continueOnSuccess && !focus )
        {
            monitor.Error( $"'{_oContinue}' applies to '{_oFocus}' that must be specified." );
            return Task.FromResult( false );
        }
        // In a non-CI build only the pivots are read from their "dev/" branch: the work in progress of an upstream
        // would be invisible, and this is precisely what "--focus" is about.
        if( regular && focus )
        {
            monitor.Error( $"'{_oRegular}' and '{_oFocus}' are exclusive: '{_oFocus}' needs the \"dev/\" branches of the upstreams that only a CI build considers." );
            return Task.FromResult( false );
        }
        return regular
            ? DoNonCIAsync( monitor, context, branch, maxDop, all, skipTests, forceTests, withTests, dryRun, isPullBuild: false, publish: false, vBuildImpacts, vWithAssets )
            : DoCIAsync( monitor, context, branch, maxDop, all, skipTests, forceTests, withTests, ciForce, dryRun, isPullBuild: false, publish: false, vBuildImpacts, vWithAssets, focus, continueOnSuccess );
    }

    /// <summary>
    /// Extends build by publishing the build artefacts on success.
    /// <para>
    /// Nothing is published untested: there is no "--skip-tests" and the releases that are published but not built
    /// run their tests if they never ran on their commit (as with "--with-tests").
    /// </para>
    /// </summary>
    /// <param name="monitor"></param>
    /// <param name="context"></param>
    /// <param name="branch"></param>
    /// <param name="maxDop"></param>
    /// <param name="regular"></param>
    /// <param name="ciForce"></param>
    /// <param name="forceTests"></param>
    /// <param name="dryRun"></param>
    /// <param name="all"></param>
    /// <returns></returns>
    [Description( "[Folders] Build-Test-Package and propagates packages from the current repositories to their consumers and publishes all the artifacts.",
                  Summary = "[Folders] Build-Test-Package and publish all the artifacts." )]
    [CommandPath( "publish" )]
    public Task<bool> PublishAsync( IActivityMonitor monitor,
                                    CKliEnv context,
                                    [Description( _dBranch )]
                                    [OptionName( _oBranch )]
                                    string? branch = null,
                                    [Description( _dMaxDoP )]
                                    string? maxDop = null,
                                    [Description( _dRegular )]
                                    [OptionName( _oRegular )]
                                    bool regular = false,
                                    [Description( _dCIForce )]
                                    [OptionName(_oCIForce)]
                                    bool ciForce = false,
                                    [Description( _dForceTests )]
                                    bool forceTests = false,
                                    [Description( _dDryRun )]
                                    [OptionName(_oDryRun)]
                                    bool dryRun = false,
                                    [Description( "Publish all the Repos, not only the current repositories and their consumers." )]
                                    bool all = false,
                                    [Description( JsonScreen.FlagDescription )]
                                    bool json = false )
    {
        if( !context.CheckJsonFlag( monitor, json, out _ )
            || !CheckRegularAndCIForce( monitor, regular, ciForce ) ) return Task.FromResult( false );
        return UnderPublishLockAsync( monitor, dryRun, () => regular
          ? DoNonCIAsync( monitor, context, branch, maxDop, all, skipTests: false, forceTests, withTests: true, dryRun, isPullBuild: false, publish: true, BuildImpacts.Error, withAssets: [] )
          : DoCIAsync( monitor, context, branch, maxDop, all, skipTests: false, forceTests, withTests: true, ciForce, dryRun, isPullBuild: false, publish: true, BuildImpacts.Error, withAssets: [] ) );
    }

    /// <summary>
    /// "Upstream Build". Upstream repositories are considered. 
    /// </summary>
    /// <param name="monitor"></param>
    /// <param name="context"></param>
    /// <param name="branch"></param>
    /// <param name="maxDop"></param>
    /// <param name="regular"></param>
    /// <param name="ciForce"></param>
    /// <param name="skipTests"></param>
    /// <param name="forceTests"></param>
    /// <param name="withTests"></param>
    /// <param name="dryRun"></param>
    /// <param name="all"></param>
    /// <returns></returns>
    [Description( """
        [Folders] Upstream closure build: considers the producers of the current repositories, propagates
        packages to their consumers, keeping them local.
        """,
        Summary = "[Folders] Upstream closure build: builds the producers of the current repositories." )]
    [CommandPath( "*build" )]
    public Task<bool> StarBuildAsync( IActivityMonitor monitor,
                                      CKliEnv context,
                                      [Description( _dBranch )]
                                      [OptionName( _oBranch )]
                                      string? branch = null,
                                      [Description( _dMaxDoP )]
                                      string? maxDop = null,
                                      [Description( _dBuildImpacts )]
                                      [OptionName( _oBuildImpacts )]
                                      string? buildImpacts = null,
                                      [Description( _dWithAssets )]
                                      [OptionName( _oWithAssets )]
                                      string[]? withAssets = null,
                                      [Description( _dRegular )]
                                      [OptionName( _oRegular )]
                                      bool regular = false,
                                      [Description( _dCIForce )]
                                      [OptionName(_oCIForce)]
                                      bool ciForce = false,
                                      [Description( _dSkipTests )]
                                      bool skipTests = false,
                                      [Description( _dForceTests )]
                                      bool forceTests = false,
                                      [Description( _dWithTests )]
                                      bool withTests = false,
                                      [Description( _dDryRun )]
                                      [OptionName(_oDryRun)]
                                      bool dryRun = false,
                                      [Description( "Build all the Repos, not only the ones that consume or produce the current repositories." )]
                                      bool all = false,
                                      [Description( JsonScreen.FlagDescription )]
                                      bool json = false )
    {
        if( !context.CheckJsonFlag( monitor, json, out _ )
            || !CheckRegularAndCIForce( monitor, regular, ciForce )
            || !ParseBuildImpacts( monitor, buildImpacts, out var vBuildImpacts )
            || !ParseWithAssets( monitor, withAssets, out var vWithAssets ) )
        {
            return Task.FromResult( false );
        }
        return regular
         ? DoNonCIAsync( monitor, context, branch, maxDop, all, skipTests, forceTests, withTests, dryRun, isPullBuild: true, publish: false, vBuildImpacts, vWithAssets )
         : DoCIAsync( monitor, context, branch, maxDop, all, skipTests, forceTests, withTests, ciForce, dryRun, isPullBuild: true, publish: false, vBuildImpacts, vWithAssets );
    }

    /// <summary>
    /// "Upstream Build" and publish artefacts on success. Nothing is published untested (see <see cref="PublishAsync"/>).
    /// </summary>
    /// <param name="monitor"></param>
    /// <param name="context"></param>
    /// <param name="branch"></param>
    /// <param name="maxDop"></param>
    /// <param name="regular"></param>
    /// <param name="ciForce"></param>
    /// <param name="forceTests"></param>
    /// <param name="dryRun"></param>
    /// <param name="all"></param>
    /// <returns></returns>
    [Description( """
        [Folders] Upstream closure publish: considers the producers of the current repositories, propagates
        packages to their consumers and publishes all the artifacts.
        """,
        Summary = "[Folders] Upstream closure publish: publishes the producers of the current repositories." )]
    [CommandPath( "*publish" )]
    public Task<bool> StarPublishAsync( IActivityMonitor monitor,
                                        CKliEnv context,
                                        [Description( _dBranch )]
                                        [OptionName( _oBranch )]
                                        string? branch = null,
                                        [Description( _dMaxDoP )]
                                        string? maxDop = null,
                                        [Description( _dRegular )]
                                        [OptionName( _oRegular )]
                                        bool regular = false,
                                        [Description( _dCIForce )]
                                        [OptionName(_oCIForce)]
                                        bool ciForce = false,
                                        [Description( _dForceTests )]
                                        bool forceTests = false,
                                        [Description( _dDryRun )]
                                        [OptionName(_oDryRun)]
                                        bool dryRun = false,
                                        [Description( "Publish all the Repos, not only the ones that consume or produce the current repositories." )]
                                        bool all = false,
                                        [Description( JsonScreen.FlagDescription )]
                                        bool json = false )
    {
        if( !context.CheckJsonFlag( monitor, json, out _ )
            || !CheckRegularAndCIForce( monitor, regular, ciForce ) ) return Task.FromResult( false );
        return UnderPublishLockAsync( monitor, dryRun, () => regular
         ? DoNonCIAsync( monitor, context, branch, maxDop, all, skipTests: false, forceTests, withTests: true, dryRun, isPullBuild: true, publish: true, BuildImpacts.Error, withAssets: [] )
         : DoCIAsync( monitor, context, branch, maxDop, all, skipTests: false, forceTests, withTests: true, ciForce, dryRun, isPullBuild: true, publish: true, BuildImpacts.Error, withAssets: [] ) );
    }

    // "--build-impacts <commit|discard>": no value is BuildImpacts.Error.
    static bool ParseBuildImpacts( IActivityMonitor monitor, string? value, out BuildImpacts buildImpacts )
    {
        buildImpacts = BuildImpacts.Error;
        if( value == null ) return true;
        if( value.Equals( "commit", StringComparison.OrdinalIgnoreCase ) )
        {
            buildImpacts = BuildImpacts.Commit;
            return true;
        }
        if( value.Equals( "discard", StringComparison.OrdinalIgnoreCase ) )
        {
            buildImpacts = BuildImpacts.Discard;
            return true;
        }
        monitor.Error( $"Invalid '{_oBuildImpacts}' value '{value}': it must be 'commit' or 'discard'." );
        return false;
    }

    // "--with-assets [values]": null when absent, empty for everything, otherwise the distinct sorted values (they are
    // recorded in the version tag: BuildContentInfo.AssetsRequest).
    static bool ParseWithAssets( IActivityMonitor monitor, string[]? values, out ImmutableArray<string>? withAssets )
    {
        withAssets = null;
        if( values == null ) return true;
        var invalid = values.Where( v => !BuildContentInfo.IsValidAssetsRequestValue( v ) ).ToList();
        if( invalid.Count > 0 )
        {
            monitor.Error( $"Invalid '{_oWithAssets}' values: {invalid.Select( v => $"'{v}'" ).Concatenate()}. A value cannot be empty nor contain a comma or a white space." );
            return false;
        }
        withAssets = values.Distinct().Order( StringComparer.Ordinal ).ToImmutableArray();
        return true;
    }

    // "--ci.0" asks for a CI version: it cannot be combined with "--regular", which asks for the opposite.
    static bool CheckRegularAndCIForce( IActivityMonitor monitor, bool regular, bool ciForce )
    {
        if( regular && ciForce )
        {
            monitor.Error( $"'{_oRegular}' and '{_oCIForce}' are exclusive: '{_oCIForce}' builds a CI version." );
            return false;
        }
        return true;
    }

    async Task<bool> DoCIAsync( IActivityMonitor monitor,
                          CKliEnv context,
                          string? branch,
                          string? maxDop,
                          bool all,
                          bool skipTests,
                          bool forceTests,
                          bool withTests,
                          bool ciForce,
                          bool dryRun,
                          bool isPullBuild,
                          bool publish,
                          BuildImpacts buildImpacts,
                          ImmutableArray<string>? withAssets,
                          bool focus = false,
                          bool continueOnSuccess = false )
    {
        if( !ParseInteger( monitor, "--max-dop", maxDop, out var vMaxDoP, 4 )
            || !HandleForceSkipTests( monitor, skipTests, forceTests, withTests, out bool? runTest ) )
        {
            return false;
        }
        var roadmap = ComputeAndDisplayRoadmap( monitor, context, isPullBuild, ciForce ? CIBuildMode.CIForce : CIBuildMode.CI, mustPublish: publish, branch, all, dryRun, runTest, withTests, withAssets, focus, continueOnSuccess );
        if( roadmap == null )
        {
            return false;
        }
        // A CI build doesn't check the upstreams. A CI publication does, with warnings only: it names the upstreams
        // that agree.
        if( publish && !await CheckUpstreamsAsync( monitor, context, roadmap, isRegular: false ).ConfigureAwait( false ) )
        {
            return false;
        }
        return dryRun
                ? await RaiseRoadmapBuildEvent( monitor, context, roadmap, vMaxDoP, runTest ).ConfigureAwait( false )
                : await DoRunAsync( monitor, context, vMaxDoP, runTest, buildImpacts, roadmap ).ConfigureAwait( false );
    }

    async Task<bool> DoNonCIAsync( IActivityMonitor monitor,
                             CKliEnv context,
                             string? branch,
                             string? maxDop,
                             bool all,
                             bool skipTests,
                             bool forceTests,
                             bool withTests,
                             bool dryRun,
                             bool isPullBuild,
                             bool publish,
                             BuildImpacts buildImpacts,
                             ImmutableArray<string>? withAssets )
    {
        if( skipTests )
        {
            monitor.Info( ScreenType.ScreenTag, $"The --skip-tests option is ignored when building a regular version ('{_oRegular}')." );
        }
        // "--skip-tests" is ignored: only the "--force-tests" and "--with-tests" combination is checked.
        if( !HandleForceSkipTests( monitor, skipTests: false, forceTests, withTests, out bool? runTest ) )
        {
            return false;
        }
        var roadmap = ComputeAndDisplayRoadmap( monitor, context, isPullBuild, CIBuildMode.Regular, mustPublish: publish, branch, all, dryRun, runTest, withTests, withAssets );
        if( roadmap == null || !ParseInteger( monitor, "--max-dop", maxDop, out var vMaDxDop, 4 ) )
        {
            return false;
        }
        // Before any build (a regular build integrates the "dev/" branches) and also for a --dry-run, which then
        // reports what the real run would refuse.
        if( !await CheckUpstreamsAsync( monitor, context, roadmap, isRegular: true ).ConfigureAwait( false ) )
        {
            return false;
        }
        return dryRun
                ? await RaiseRoadmapBuildEvent( monitor, context, roadmap, vMaDxDop, runTest ).ConfigureAwait( false )
                : await DoRunAsync( monitor, context, vMaDxDop, runTest, buildImpacts, roadmap ).ConfigureAwait( false );
    }

    async Task<bool> DoRunAsync( IActivityMonitor monitor, CKliEnv context, int vMaxDoP, bool? runTest, BuildImpacts buildImpacts, Roadmap roadmap )
    {
        // Before any build: a regular build integrates the "dev/" branches into their base branch, so what can be
        // refused from the roadmap alone (the publication gate) must be refused here.
        if( _onRoadmapBuilding.HasHandlers )
        {
            using( monitor.OpenTrace( $"Raising RoadmapBuilding event." ) )
            {
                var e = new RoadmapBuildingEventArgs( monitor, context, World, roadmap, runTest );
                if( !await _onRoadmapBuilding.SafeRaiseAsync( monitor, e ).ConfigureAwait( false ) || !e.Success )
                {
                    return false;
                }
            }
        }
        var results = await roadmap.BuildAsync( monitor, context, this, runTest, buildImpacts, vMaxDoP, PrimaryPluginContext.Cancellation ).ConfigureAwait( false );
        if( results == null && !roadmap.IsStoppedAfterFocus )
        {
            return false;
        }
        // "--with-tests": the solutions that are not built and must be tested (their TestStatus says so). A
        // publication tests what it publishes itself (with the releases of the parent branches) while it
        // holds the publication lock: the Publish plugin calls EnsureTestedAsync.
        if( !roadmap.MustPublish )
        {
            var toTest = roadmap.GetReleasesToTest().ToList();
            if( toTest.Count > 0
                && !await EnsureTestedAsync( monitor, context, toTest, forceTests: runTest == true, vMaxDoP, PrimaryPluginContext.Cancellation ).ConfigureAwait( false ) )
            {
                return false;
            }
        }
        // A "--focus" build that stopped after the successful builds of the pivots and their upstreams (results is
        // null) succeeded: the roadmap is not complete but the RoadmapBuild event is raised (the local profile
        // describes what has been built). A focused build never publishes.
        Throw.DebugAssert( results != null || !roadmap.MustPublish );
        return await RaiseRoadmapBuildEvent( monitor, context, roadmap, vMaxDoP, runTest ).ConfigureAwait( false );
    }

    async Task<bool> RaiseRoadmapBuildEvent( IActivityMonitor monitor, CKliEnv context, Roadmap roadmap, int maxDop, bool? runTest )
    {
        // Here, results.Length can be 0: everything was already built, we blindly raise the event,
        // it's up to the listeners to handle this (roadmap.SolutionBuildCount can be 0).
        if( _onRoadmapBuild.HasHandlers )
        {
            using( monitor.OpenTrace( $"Raising RoadmapBuild event." ) )
            {
                var e = new RoadmapBuildEventArgs( monitor, context, World, roadmap, maxDop, runTest );
                if( !await _onRoadmapBuild.SafeRaiseAsync( monitor, e ).ConfigureAwait( false ) || !e.Success )
                {
                    return false;
                }
            }
        }
        else
        {
            monitor.Info( $"No listener to the RoadmapBuild event." );
        }
        return true;
    }

    Roadmap? ComputeAndDisplayRoadmap( IActivityMonitor monitor,
                                       CKliEnv context,
                                       bool isPullBuild,
                                       CIBuildMode ciBuildMode,
                                       bool mustPublish,
                                       string? branch,
                                       bool all,
                                       bool dryRun,
                                       bool? runTest,
                                       bool withTests,
                                       ImmutableArray<string>? withAssets,
                                       bool focus = false,
                                       bool continueOnSuccess = false )
    {
        // Consider the repositories selected by current path as the Pivots.
        var pivots = all
                        ? World.GetAllDefinedRepo( monitor )
                        : World.GetAllDefinedRepo( monitor, context.CurrentDirectory, allowEmpty: false );
        if( pivots == null )
        {
            return null;
        }
        if( branch == null )
        {
            branch = GetBranchName( monitor, pivots[0] );
            for( int  i = 1; i < pivots.Count; ++i )
            {
                var bOther = GetBranchName( monitor, pivots[i] );
                if( bOther != branch )
                {
                    monitor.Error( $"""
                                     Multiple Repo are selected and current checked out branches differ, the --branch <name> must be specified.
                                     (At least, '{pivots[0].DisplayPath}' is on '{branch}' and '{pivots[i].DisplayPath}' is on '{bOther}'.)
                                     """ );
                    return null;
                }
            }
            if( branch == "(no branch)" )
            {
                monitor.Error( $"""
                                A branch must be checked out or the --branch <name> must be specified.
                                (At least, '{pivots[0].DisplayPath}' is on detached head state).
                                """ );
                return null;
            }
            monitor.Info( ScreenType.ScreenTag, $"Selecting --branch '{branch}'." );
        }
        // If we are not on a known branch (defined by the Branch Model), give up.
        var branchName = _branchModel.BranchNamespace.FindRequired( monitor, branch );
        if( branchName == null )
        {
            return null;
        }
        // We have a branch name. 

        // When --all is specified, all the repositories are pivots and the actual branch name considered by
        // the hot graph will be the most instable one of all the repositories (but at least as stable as the
        // branchName resolved above of course).
        var hotGraph = _hotZone.GetHotGraph( monitor, branchName, ciBuildMode != CIBuildMode.Regular, pivots );
        if( hotGraph == null ) return null;

        if( focus && !hotGraph.HasPivots )
        {
            monitor.Warn( $"'{_oFocus}' is ignored: all the repositories are selected, there is no pivot to focus on." );
            focus = false;
        }
        var roadmap = Roadmap.Create( monitor, _versionTag, _artifactHandler, hotGraph, isPullBuild, ciBuildMode, mustPublish, dryRun,
                                      focus,
                                      stopAfterFocus: focus && !continueOnSuccess,
                                      ( repo, tree ) => _repoBuilder.Get( monitor, repo ).HasTestRun( monitor, tree ),
                                      runTest,
                                      withTests,
                                      withAssets );
        if( roadmap != null  )
        {
            if( context.Screen is JsonScreen json )
            {
                json.SetData( "roadmap", roadmap.ToJson() );
            }
            else
            {
                context.Screen.Display( roadmap.ToRenderable );
            }
            // <Build ReleaseOnWindows="true" />: a regular build integrates the "dev/" branches and commits
            // before the core build, so the refusal comes here (a "--dry-run" reports it). The versions are the
            // ones this roadmap builds and, when it publishes, the already built ones that it sends: the core
            // build is never called for these.
            bool allowed = true;
            foreach( var s in roadmap.OrderedSolutions )
            {
                if( s.MustBuild || (mustPublish && s.PublishableStatus > PublishableStatus.AlreadyPublished) )
                {
                    allowed &= _repoBuilder.CheckReleaseOS( monitor, s.Repo, s.TargetVersion );
                }
            }
            if( !allowed ) return null;
        }
        return roadmap;

        // The git name of a "dev/" branch is "@lts/dev/X" in a Long Term Support world: RemoveDevPrefix handles it.
        string GetBranchName( IActivityMonitor monitor, Repo r ) => _branchModel.BranchNamespace.RemoveDevPrefix( r.GitStatus.CurrentBranchName, out _ );
    }

    static bool HandleForceSkipTests( IActivityMonitor monitor, bool skipTests, bool forceTests, bool withTests, out bool? runTest )
    {
        runTest = null;
        if( withTests && skipTests )
        {
            monitor.Error( $"Invalid flags combination: --skip-tests and --with-tests cannot be both specified." );
            return false;
        }
        if( forceTests )
        {
            if( skipTests )
            {
                monitor.Error( $"Invalid flags combination: --skip-test and --force-test cannot be both specified." );
                return false;
            }
            runTest = true;
        }
        else if( skipTests )
        {
            runTest = false;
        }
        return true;
    }

    async Task<BuildResult?> CoreBuildAsync( IActivityMonitor monitor,
                                             CKliEnv context,
                                             VersionTagInfo versionInfo,
                                             Commit buildCommit,
                                             SVersion targetVersion,
                                             bool? runTest,
                                             bool forceRebuild,
                                             BuildImpacts buildImpacts,
                                             ImmutableArray<string>? withAssets,
                                             CancellationToken cancellation )
    {
        // We reproduce the "building/", "local/" or nothing (published): we don't set
        // the parsed prefix: the version is unchanged.
        Throw.DebugAssert( "When calling this, the targetVersion must specify its final prefix.",
                           targetVersion.ParsedPrefix != null || targetVersion.IsBuildingOrLocal() );

        // <Build ReleaseOnWindows="true" />: every package passes here. This is the first statement: the
        // shortcut below returns packages that are already built.
        if( !_repoBuilder.CheckReleaseOS( monitor, versionInfo.Repo, targetVersion ) ) return null;

        // Obtain the RepoBuilder for the Repo.
        var repoBuilder = _repoBuilder.Get( monitor, versionInfo.Repo );
        // Should we run the tests?
        runTest ??= !repoBuilder.HasTestRun( monitor, buildCommit );

        if( cancellation.IsCancellationRequested ) return null;

        // If we can avoid the build (because forceRebuild is false), we skip the build only if the tag has not been deleted:
        // this supports a "natural" force rebuild for the user by deleting the version tag.
        if( !forceRebuild )
        {
            // A version built without the requested assets is built again.
            if( versionInfo.TryGetTagCommit( targetVersion, out var buildTagCommit )
                && !buildTagCommit.IsFakeVersion
                && buildTagCommit.BuildContentInfo.HasGeneratedAssets( withAssets ) )
            {
                if( _artifactHandler.HasAllArtifacts( monitor, versionInfo.Repo, targetVersion, buildTagCommit.BuildContentInfo, out var assetsFolder ) )
                {
                    // build is not required... But may be running tests is required.
                    if( !runTest.Value )
                    {
                        // Here, the BuildResult.Version can be "local/" or not but it is synchronized with the tag name.
                        monitor.Info( $"Useless build for '{versionInfo.Repo.DisplayPath}/{targetVersion}' skipped." );
                        return new BuildResult( versionInfo.Repo,
                                                buildTagCommit.Tag,
                                                buildTagCommit.Version,
                                                buildTagCommit.BuildContentInfo,
                                                assetsFolder,
                                                skippedBuild: true );
                    }
                }
            }
        }

        if( cancellation.IsCancellationRequested ) return null;

        // forceRebuild is the only degree of freedom here: it allows the target version to already
        // exist on another commit.
        var buildInfo = versionInfo.TryGetCommitBuildInfo( monitor, buildCommit, targetVersion, allowRebuildVersion: forceRebuild );
        if( buildInfo == null )
        {
            return null;
        }
        var result = await CheckedOutBuildAsync( monitor, context, versionInfo, buildCommit, targetVersion, runTest.Value, forceRebuild, buildImpacts, withAssets, repoBuilder, buildInfo, cancellation ).ConfigureAwait( false );
        // A forced rebuild of a published version updates its version tag content: this is locally complete
        // and must be shared, other clones would otherwise keep the previous tag and have to rebuild it again.
        // ("building/" versions are the roadmap and fix workflows: they are published, if ever, by the publish step.)
        if( result != null
            && forceRebuild
            && !result.Version.IsBuildingOrLocal() )
        {
            if( !versionInfo.Repo.GitRepository.AddPersistentDeferredPushRefSpecs( monitor, [$"+{result.VersionTag.CanonicalName}"] ) )
            {
                return null;
            }
            monitor.Info( $"Rebuilt tag '{result.VersionTag.FriendlyName}' in '{versionInfo.Repo.DisplayPath}' will be pushed by the next push." );
        }
        return result;
    }

    // Checks out the build commit, calls the BuilderFunction, handles the impacts of the build, resets the
    // working folder, publishes the packages in the local feed, tags the version and restores the head.
    // Everything here is what every build must do: the BuilderFunction (that a test harness replaces) only
    // builds, tests and packs.
    async Task<BuildResult?> CheckedOutBuildAsync( IActivityMonitor monitor,
                                                   CKliEnv context,
                                                   VersionTagInfo versionInfo,
                                                   Commit buildCommit,
                                                   SVersion targetVersion,
                                                   bool runTest,
                                                   bool forceRebuild,
                                                   BuildImpacts buildImpacts,
                                                   ImmutableArray<string>? withAssets,
                                                   RepoBuilder repoBuilder,
                                                   CommitBuildInfo buildInfo,
                                                   CancellationToken cancellation )
    {
        using var gLog = monitor.OpenTrace( $"Core build for '{buildInfo}'." );

        if( cancellation.IsCancellationRequested ) return null;

        var repo = versionInfo.Repo;
        //
        // We ensure that the working folder is checked out on the buildCommit content tree.
        // We restore the current branch once we are done.
        // Note that the Branch Head may be a DetachedHead (internal LibGit2Sharp specialization of a Branch) but
        // we don't care: we restore the current state.
        //
        var git = repo.GitRepository;
        Branch currentHead = git.Repository.Head;
        bool mustCheckOut = currentHead.Tip.Tree.Sha != buildCommit.Tree.Sha;
        if( mustCheckOut )
        {
            monitor.Trace( $"Current working folder content is not the same as the commit '{buildCommit.Sha}' to build. Checking out a detached head." );
            if( !git.Checkout( monitor, buildCommit ) )
            {
                return null;
            }
        }
        else
        {
            if( !git.CheckCleanCommit( monitor ) )
            {
                return null;
            }
        }
        bool resetDone = false;
        // When the build fails on its impacts, they are left in the working folder (so that they can be committed
        // or ignored) unless the build commit had to be checked out: restoring the head requires a clean folder.
        bool keepImpacts = false;
        BuildOutput? output = null;
        // The tests that passed are recorded once the build succeeded: a build that fails (on its impacts for
        // instance) must run them again, they may be what changes the working folder.
        bool testsPassed = false;
        try
        {
            for(; ; )
            {
                // The working folder must not carry what a previous build generated: this is a property of the build
                // itself, not of the BuilderFunction that happens to be installed, so it is done here rather than in
                // RepoBuilder.BuildAsync (which a test harness replaces wholesale).
                if( !_repoBuilder.DeleteBeforeBuild( monitor, repo ) )
                {
                    return null;
                }
                try
                {
                    output = await _builderFunction( monitor, context, versionInfo, buildCommit, runTest, withAssets, repoBuilder, buildInfo, cancellation ).ConfigureAwait( false );
                }
                catch( Exception ex )
                {
                    monitor.Error( $"Build failed for '{repo.DisplayPath}' on commit '{buildCommit.Sha}'.", ex );
                }
                if( output == null || cancellation.IsCancellationRequested ) return null;
                testsPassed |= runTest;

                var impacts = GetBuildImpacts( git );
                if( impacts.Count == 0 ) break;
                if( buildImpacts == BuildImpacts.Discard )
                {
                    monitor.Warn( ScreenType.ScreenTag, $"""
                        The build of '{buildInfo}' changed {impacts.Count} files, they are discarded (--build-impacts discard):
                        {impacts.Concatenate( Environment.NewLine )}
                        """ );
                    break;
                }
                if( buildImpacts == BuildImpacts.Error )
                {
                    keepImpacts = !mustCheckOut;
                    monitor.Error( $"""
                        The build of '{buildInfo}' changed {impacts.Count} files:
                        {impacts.Concatenate( Environment.NewLine )}
                        The files that a build creates, modifies or deletes must be committed or ignored: use "ckli build --build-impacts commit" (or "--build-impacts discard"), or ignore them with a '.gitignore' pattern.
                        {GetKeptImpactsMessage( mustCheckOut )}
                        """ );
                    return null;
                }
                Throw.DebugAssert( buildImpacts == BuildImpacts.Commit );
                // The second build (of the amended commit) must have no impacts.
                buildImpacts = BuildImpacts.Error;
                var amended = CommitBuildImpacts( monitor, git, buildCommit, mustCheckOut, impacts, buildInfo );
                if( amended == null )
                {
                    keepImpacts = !mustCheckOut;
                    return null;
                }
                // The tests ran on the content of the amended commit (the working folder with the impacts):
                // they are not run again and are recorded on the amended commit once it is built.
                runTest = false;
                // Builds the amended commit: the assemblies must reference it, not the commit that has been replaced.
                FileHelper.DeleteFolder( monitor, output.PackagesFolder );
                output = null;
                buildCommit = amended;
                var amendedInfo = versionInfo.TryGetCommitBuildInfo( monitor, buildCommit, targetVersion, allowRebuildVersion: forceRebuild );
                if( amendedInfo == null ) return null;
                buildInfo = amendedInfo;
                monitor.Info( ScreenType.ScreenTag, $"Building '{buildInfo}' again from the amended commit." );
            }
            // The working folder is cleaned up, and we are rather aggressive here: we use a git reset hard,
            // delete any untracked files and eventually removes any empty folder.
            //
            // If we cannot reset the working folder, we don't want to ignore this at all: the build fails.
            if( !git.ResetHard( monitor, out _ ) )
            {
                monitor.Error( $"Unable to reset the working folder after build. This should not happen: failing the build." );
                return null;
            }
            // This may fail (we just warn).
            FileHelper.DeleteEmptyFoldersBelow( monitor, repo.WorkingFolder, CK.Core.LogLevel.Warn );
            resetDone = true;

            if( !_artifactHandler.Get( monitor, repo ).PublishToNuGetLocalFeed( monitor, buildInfo.Version, output.PackagesFolder, out var publishedPackages ) )
            {
                return null;
            }
            // The "//ck-package" directives of "Deployment/GenerateAssets.cs" are first class references that
            // "dotnet package list" doesn't see: they are consumed by this build (the packages end up inside its assets).
            if( !GenerateAssetsScript.ReadFirstClassPackages( monitor, buildCommit, out var scriptPackages ) )
            {
                return null;
            }
            var consumed = scriptPackages.IsEmpty
                            ? output.Consumed
                            : output.Consumed.Union( scriptPackages ).Order().ToImmutableArray();
            var content = new BuildContentInfo( consumed,
                                                publishedPackages,
                                                output.AssetFileNames,
                                                output.Transitive,
                                                output.AssetsNotGenerated,
                                                output.AssetsRequest );
            var (tag, version) = buildInfo.ApplyReleaseBuildTag( monitor, context, content );
            if( tag == null )
            {
                return null;
            }
            Throw.DebugAssert( version != null );
            if( testsPassed )
            {
                repoBuilder.SetTestRun( monitor, buildCommit );
            }
            return new BuildResult( repo, tag, version, content, output.AssetsFolder, skippedBuild: false );
        }
        finally
        {
            if( output != null ) FileHelper.DeleteFolder( monitor, output.PackagesFolder );
            if( !resetDone && !keepImpacts )
            {
                git.ResetHard( monitor, out var _ );
                FileHelper.DeleteEmptyFoldersBelow( monitor, repo.WorkingFolder, CK.Core.LogLevel.Warn );
            }
            if( mustCheckOut )
            {
                monitor.Trace( "Restoring working folder to its previous head." );
                git.Checkout( monitor, currentHead, deleteIgnored: true );
            }
        }
    }

    // The last line of the error of a build that fails on its impacts: what became of them.
    static string GetKeptImpactsMessage( bool mustCheckOut ) => mustCheckOut
        ? "They have been discarded: the built commit is not the checked out one, the working folder is restored to its previous head."
        : "They are left in the working folder: commit them, or discard them before building with \"--build-impacts\".";

    // The files that the build created, modified or deleted (ignored files are not impacts).
    static List<string> GetBuildImpacts( GitRepository git )
    {
        var status = git.Repository.RetrieveStatus( new StatusOptions
        {
            IncludeUntracked = true,
            RecurseUntrackedDirs = true,
            IncludeIgnored = false,
            DetectRenamesInIndex = false,
            DetectRenamesInWorkDir = false
        } );
        var impacts = new List<string>();
        foreach( var e in status )
        {
            var s = e.State;
            if( s == FileStatus.Unaltered || (s & FileStatus.Ignored) != 0 ) continue;
            var kind = (s & (FileStatus.NewInWorkdir | FileStatus.NewInIndex)) != 0
                        ? "created"
                        : (s & (FileStatus.DeletedFromWorkdir | FileStatus.DeletedFromIndex)) != 0
                            ? "deleted"
                            : "modified";
            impacts.Add( $"  {kind}: {e.FilePath}" );
        }
        impacts.Sort( StringComparer.Ordinal );
        return impacts;
    }

    // Amends the build commit with the impacts of its build. Returns the amended commit or null on error.
    static Commit? CommitBuildImpacts( IActivityMonitor monitor,
                                       GitRepository git,
                                       Commit buildCommit,
                                       bool mustCheckOut,
                                       List<string> impacts,
                                       CommitBuildInfo buildInfo )
    {
        // Amending keeps the commit depth, hence the version: the version tag lands on the commit that contains
        // the impacts. This requires the build commit to be the tip of the checked out branch and not pushed.
        string? reason = mustCheckOut || git.Repository.Info.IsHeadDetached || git.Repository.Head.Tip.Sha != buildCommit.Sha
                            ? "the built commit is not the tip of the checked out branch"
                            : !git.CanAmendCommit
                                ? $"the built commit has been pushed (branch '{git.CurrentBranchName}')"
                                : null;
        if( reason != null )
        {
            monitor.Error( $"""
                The build of '{buildInfo}' changed {impacts.Count} files:
                {impacts.Concatenate( Environment.NewLine )}
                They cannot be committed (--build-impacts commit): {reason}.
                Commit or ignore them, then build again.
                {GetKeptImpactsMessage( mustCheckOut )}
                """ );
            return null;
        }
        if( git.Commit( monitor,
                        "Changes made by the build.",
                        CommitBehavior.AmendIfPossibleAndPrependPreviousMessage ) != CommitResult.Amended )
        {
            monitor.Error( $"Unable to amend the commit '{buildCommit.Sha}' with the changes made by the build of '{buildInfo}'." );
            return null;
        }
        var amended = git.Repository.Head.Tip;
        monitor.Info( ScreenType.ScreenTag, $"""
            The build of '{buildInfo}' changed {impacts.Count} files, they are amended to its commit (--build-impacts commit):
            {impacts.Concatenate( Environment.NewLine )}
            """ );
        return amended;
    }

    static async Task<BuildOutput?> RealBuildAsync( IActivityMonitor monitor,
                                                    CKliEnv context,
                                                    VersionTagInfo versionInfo,
                                                    Commit buildCommit,
                                                    bool runTest,
                                                    ImmutableArray<string>? withAssets,
                                                    RepoBuilder repoBuilder,
                                                    CommitBuildInfo buildInfo,
                                                    CancellationToken cancellation )
    {
        return await repoBuilder.BuildAsync( monitor,
                                             context,
                                             buildInfo,
                                             runTest,
                                             withAssets,
                                             cancellation ).ConfigureAwait( false );
    }

}
