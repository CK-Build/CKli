using CK.Core;
using CK.Packaging.Abstractions;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Build.Plugin;
using CKli.Core;
using CKli.HotZone.Plugin;
using CKli.VersionTag.Plugin;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.Publish.Plugin;

/// <summary>
/// Handles publication of repositories.
/// </summary>
public sealed class PublishPlugin : PrimaryPluginBase
{
    readonly BuildPlugin _build;
    readonly ArtifactHandlerPlugin _artifactHandler;
    readonly BranchModelPlugin _branchModel;
    readonly VersionTagPlugin _versionTag;
    readonly bool _keepLocalReleaseAfterPublish;
    PublishedFolder? _publishedFolder;

    /// <summary>
    /// Initializes a new publish plugin.
    /// </summary>
    /// <param name="primaryContext">The CKli plugin context.</param>
    /// <param name="build">The build plugin.</param>
    /// <param name="artifactHandler">The artifact handler plugin.</param>
    /// <param name="versionTag">The version tag plugin.</param>
    public PublishPlugin( PrimaryPluginContext primaryContext,
                          BuildPlugin build,
                          ArtifactHandlerPlugin artifactHandler,
                          BranchModelPlugin branchModel,
                          VersionTagPlugin versionTag )
        : base( primaryContext )
    {
        World.Events.PluginInfo += PluginInfoRequested;
        World.Events.CreateLTS.Sync += LTSCreated;
        _build = build;
        _artifactHandler = artifactHandler;
        _branchModel = branchModel;
        _versionTag = versionTag;
        // Publishing normally destroys the local release: its packages are now available from the feeds.
        // A test harness (and a user who wants to keep playing with the produced artifacts) sets
        // <Publish KeepLocalReleaseAfterPublish="true" /> to skip that housekeeping.
        _keepLocalReleaseAfterPublish = (bool?)primaryContext.Configuration.XElement.Attribute( XNames.KeepLocalReleaseAfterPublish ) ?? false;
        // Sync: the gate is computed from the roadmap and the version tags, there is nothing to await.
        _build.OnRoadmapBuilding.Sync += OnRoadmapBuilding;
        _build.OnRoadmapBuild.Async += OnRoadmapBuildAsync;
        _build.OnFixBuild.Async += OnFixBuildAsync;
        // Sync: this handler is file IO and git, there is nothing to await. The event is a PerfectEvent,
        // so this choice is ours alone - another listener can take the Async or ParallelAsync slot.
        _versionTag.VersionDeprecated.Sync += OnVersionDeprecated;
        _versionTag.VersionDeprecationPreview.Sync += OnVersionDeprecated;
        World.Events.StackMerged.Sync += OnStackMerged;
    }

    void OnStackMerged( IActivityMonitor monitor, StackMergedEventArgs e )
    {
        if( RebuildMergedIndexes( monitor, e.MergedPaths, out bool success ) && !success )
        {
            e.SetFailed();
        }
    }

    // Rebuilds and commits the index of every World's Published folder that the merge touched.
    // Returns false when no index has been touched (success is then true).
    bool RebuildMergedIndexes( IActivityMonitor monitor, ImmutableArray<NormalizedPath> mergedPaths, out bool success )
    {
        success = true;
        var stack = World.StackRepository;
        var rebuilt = new List<string>();
        if( mergedPaths.Length > 0 )
        {
            foreach( var worldName in stack.WorldNames )
            {
                var folderPath = worldName.SharedDataFolder.AppendPart( StackLayout.PublishedFolderName );
                if( Directory.Exists( folderPath )
                    && mergedPaths.Any( p => stack.StackWorkingFolder.Combine( p ).StartsWith( folderPath ) ) )
                {
                    try
                    {
                        new PublishedFolder( folderPath ) { LTSWorldsProvider = GetLTSWorldsProvider( worldName ) }.RebuildIndex();
                        rebuilt.Add( folderPath.RemovePrefix( stack.StackWorkingFolder ).Path );
                    }
                    catch( Exception ex )
                    {
                        // Failing the plugins would not protect anything: the World would work without them and
                        // still be able to push the Stack.
                        monitor.Error( $"While rebuilding the '{PublishedFolder.IndexFileName}' of '{folderPath}' after a merge of the Stack.", ex );
                    }
                }
            }
        }
        if( rebuilt.Count == 0 ) return false;
        var what = $"Rebuilt the '{PublishedFolder.IndexFileName}' of '{rebuilt.Concatenate( "', '" )}' after a merge of the Stack.";
        monitor.Info( what );
        success = stack.GitRepository.Commit( monitor, what ) != CommitResult.Error;
        return true;
    }

    /// <summary>
    /// The line of the Stack's ".gitattributes" that lets git merge the <see cref="PublishedFolder.IndexFileName"/>
    /// of every World: "**/Published/index.json merge=union".
    /// </summary>
    public const string IndexMergeAttributeLine = "**/Published/" + PublishedFolder.IndexFileName + " merge=union";

    /// <summary>
    /// The index of a Published folder is derived from its profile files, and two developers publishing on the
    /// same branch both add their version at the top of the same list: a regular merge of the Stack conflicts
    /// there (and only there, since every profile is a new file).
    /// <para>
    /// So the Stack's ".gitattributes" declares the index as a <c>merge=union</c> file: the merge keeps the lines of
    /// both sides and never conflicts. The result is not an index (its order and even its Json may be broken), so
    /// every index that a merge of the Stack touched is rebuilt from its profiles and committed, before anything
    /// can push it: the merge done when the Stack has been opened (<see cref="StackRepository.MergedPaths"/>) is
    /// handled here, a later one by the <see cref="WorldEvents.StackMerged"/> event.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>True on success, false on error.</returns>
    protected override bool Initialize( IActivityMonitor monitor )
    {
        var stack = World.StackRepository;
        bool attributeAdded = EnsureIndexMergeAttribute( monitor, stack );
        if( RebuildMergedIndexes( monitor, stack.MergedPaths, out bool success ) ) return success;
        if( attributeAdded )
        {
            return stack.GitRepository.Commit( monitor, $"The Published '{PublishedFolder.IndexFileName}' files are merged by union." ) != CommitResult.Error;
        }
        return true;

        static bool EnsureIndexMergeAttribute( IActivityMonitor monitor, StackRepository stack )
        {
            var path = stack.StackWorkingFolder.AppendPart( ".gitattributes" );
            var content = File.Exists( path ) ? File.ReadAllText( path ) : "";
            if( content.Split( '\n' ).Any( l => l.Trim() == IndexMergeAttributeLine ) )
            {
                return false;
            }
            monitor.Info( $"Adding '{IndexMergeAttributeLine}' to '{path}'." );
            // The file keeps its newline, a new file has the one of the platform.
            var newLine = XmlHelper.ReadNewLine( path ) ?? Environment.NewLine;
            if( content.Length > 0 && !content.EndsWith( '\n' ) ) content += newLine;
            content += $"""

                # The Published index is derived from the profile files: a merge keeps the lines of both sides
                # and the Publish plugin rebuilds it.
                {IndexMergeAttributeLine}

                """.ReplaceLineEndings( newLine );
            File.WriteAllText( path, content );
            return true;
        }
    }

    // Only the index of the default World names the Long Term Support Worlds: the Stack url leads to it.
    Func<IEnumerable<string>>? GetLTSWorldsProvider( WorldName worldName ) => worldName.IsDefaultWorld ? GetPublishingLTSWorlds : null;

    // The LTS Worlds that publish: the ones that have a Published folder (a World that never published has nothing to read).
    IEnumerable<string> GetPublishingLTSWorlds() => World.StackRepository.WorldNames
                                                        .Where( n => !n.IsDefaultWorld && Directory.Exists( n.SharedDataFolder.AppendPart( StackLayout.PublishedFolderName ) ) )
                                                        .Select( n => n.LTSName! );

    // The Published folder is bound to the World: what the default World has published so far now belongs to the new
    // Long Term Support world (its versions are the ones below the cut). The default World starts with an empty
    // folder - with its index, so that a reader tells "nothing published yet" from "no such folder" - waiting for
    // its first publication. This index names the new LTS World (its definition file is not written yet, the Stack
    // doesn't know it): otherwise it would stay invisible until the default World publishes again.
    void LTSCreated( IActivityMonitor monitor, CreateLTSEventArgs e )
    {
        var source = PublishedFolder.RootPath;
        var target = e.LTSWorldName.SharedDataFolder.AppendPart( StackLayout.PublishedFolderName );
        var newLTSName = e.LTSWorldName.LTSName!;
        e.AddCreationStep( m =>
        {
            m.Info( $"Moving '{source}' to '{target}'." );
            if( Directory.Exists( source )
                && (!FileHelper.CopyFolder( m, source, target ) || !FileHelper.DeleteFolder( m, source )) )
            {
                return false;
            }
            try
            {
                // The new LTS World publishes: it has its Published folder and its index, even if the default
                // World never published.
                var moved = new PublishedFolder( target, createIfMissing: true );
                if( !File.Exists( moved.IndexFilePath ) )
                {
                    File.WriteAllBytes( moved.IndexFilePath, moved.CreateIndexUtf8Bytes() );
                }
                var emptied = new PublishedFolder( source, createIfMissing: true )
                {
                    LTSWorldsProvider = () => GetPublishingLTSWorlds().Append( newLTSName ).Distinct()
                };
                File.WriteAllBytes( emptied.IndexFilePath, emptied.CreateIndexUtf8Bytes() );
                _publishedFolder = null;
                return true;
            }
            catch( Exception ex )
            {
                m.Error( $"While writing the empty '{PublishedFolder.IndexFileName}' of '{source}'.", ex );
                return false;
            }
        } );
    }

    void PluginInfoRequested( PluginInfoEventArgs e )
    {
        var s = e.ScreenType;
        IRenderable message;
        if( _keepLocalReleaseAfterPublish )
        {
            message = s.Text( nameof( XNames.KeepLocalReleaseAfterPublish ), foreColor: ConsoleColor.Green )
                       .AddRight( s.Text( "is true: the $Local/NuGet packages Assets are kept after a publication." )
                                   .Box( marginLeft: 1 ) );
        }
        else
        {
            message = s.Text( nameof( XNames.KeepLocalReleaseAfterPublish ), foreColor: ConsoleColor.DarkGray )
                       .AddRight( s.Text( """is false (the default): the $Local/NuGet packages Assets are removed after a publication.""" )
                                   .Box( marginLeft: 1 ) );
        }
        e.AddMessage( PrimaryPluginContext, message );
    }

    /// <inheritdoc />
    protected override Task<bool?> OnPluginSetAsync( IActivityMonitor monitor,
                                                     PluginInfo? pluginInfo,
                                                     string attributeName,
                                                     string? attributeValue )
    {
        bool? result = null;
        if( attributeName.Equals( XNames.KeepLocalReleaseAfterPublish.LocalName, StringComparison.OrdinalIgnoreCase ) )
        {
            result = PrimaryPluginContext.Configuration.SetBooleanAttribute( monitor, XNames.KeepLocalReleaseAfterPublish, attributeValue );
        }
        return Task.FromResult( result );
    }

    // A deprecated version is still carried by every profile that was published with it: the deprecation
    // of a version and the deprecation of a profile are the same fact seen from the two sides of the
    // publication. VersionTagPlugin owns the propagation across versions (a deprecated version deprecates
    // its consumers, transitively) and this mirrors the whole result onto the profiles - which is why the
    // event carries every deprecated release and not only the one the command named.
    void OnVersionDeprecated( IActivityMonitor monitor, VersionDeprecatedEventArgs e )
    {
        // An expired deprecation has removed the version tags and its packages must leave the feeds: a
        // profile that carries one of them describes something that no longer exists, so it is deleted.
        // A deprecation still to come only marks them.
        bool expired = e.HasExpired;
        var folder = PublishedFolder;
        foreach( var p in e.DeprecatedPackages )
        {
            if( expired )
            {
                folder.OnExpiredPackage( p.PackageId, p.Version );
            }
            else
            {
                folder.OnDeprecatedPackage( p.PackageId, p.Version );
            }
        }
        // Both read every file: an unreadable one has not been considered at all.
        foreach( var (version, error) in folder.LoadErrors )
        {
            monitor.Warn( $"Unable to read the profile 'v{version}': it may carry a deprecated package.", error );
        }
        if( e.IsPreview )
        {
            // A dry run: the changes are described, then forgotten.
            var versions = folder.DirtyVersions.Select( v => $"v{v}" ).ToList();
            folder.Reload();
            e.AddPreview( versions.Count == 0
                            ? "No published profile carries any of the deprecated packages."
                            : $"{versions.Count} published profile(s) would be {(expired ? "removed" : "deprecated")}: {versions.Concatenate()}." );
            return;
        }
        if( !folder.IsDirty )
        {
            monitor.Trace( "No published profile carries any of the deprecated packages." );
            return;
        }
        int count = folder.Save();
        var what = expired
                    ? $"Removed {count} published profile(s) after the expiration of '{e.Origin}'."
                    : $"Deprecated {count} published profile(s) after the deprecation of '{e.Origin}'.";
        monitor.Info( ScreenType.ScreenTag, what );
        // The generic "Automatic pre-push commit." of PushChanges would say nothing about this: the
        // profiles that disappear from the Stack deserve a commit that names the reason.
        World.StackRepository.GitRepository.Commit( monitor, what );
        PushStack( monitor, World );
    }

    /// <summary>
    /// Gets whether the local release (its packages in the "$Local" NuGet feed and its assets) is kept
    /// after a successful publication instead of being destroyed.
    /// <para>
    /// This is the <c>&lt;Publish KeepLocalReleaseAfterPublish="true" /&gt;</c> configuration. It defaults to
    /// false. Test harnesses set it so that the version a build produced remains available to subsequent
    /// commands and assertions.
    /// </para>
    /// </summary>
    public bool KeepLocalReleaseAfterPublish => _keepLocalReleaseAfterPublish;

    /// <summary>
    /// Gets the "<see cref="LocalWorldName.SharedDataFolder"/>/Published" folder: this is
    /// ".PublicStack/Published" for the default World and ".PublicStack/{LTSName}/Published" for a Long
    /// Term Support one.
    /// <para>
    /// It is World scoped, not Stack scoped: the Worlds of a Stack publish independently and their profiles
    /// must not share a folder - nor an index, nor the next free <see cref="PublishedProfile.Version"/>
    /// Patch of the day. This follows the same convention as the plugin solution
    /// ("{SharedDataFolder}/{World}-Plugins") and the CommonFiles folder ("{SharedDataFolder}/Common").
    /// </para>
    /// </summary>
    // The packages retired by the publications that a new one on the branch follows: the latest profile of the branch
    // and the latest one of each of its parent branches (a hotter branch carries the packages of its parents). A
    // package that a publication produces again leaves its Retired set: it is not carried (see PublishedProfileBuilder).
    static IEnumerable<PackageInstance> GetPreviouslyRetired( PublishedFolder folder, BranchName branch )
    {
        var retired = new Dictionary<string, PackageInstance>( StringComparer.OrdinalIgnoreCase );
        var profiles = folder.Profiles.ToList();
        for( var b = branch; b != null; b = b.Parent )
        {
            var latest = profiles.FirstOrDefault( p => p.Version.BranchName == b.VersionBranchName );
            if( latest == null ) continue;
            foreach( var r in latest.Retired )
            {
                // The closest branch wins.
                retired.TryAdd( r.PackageId, r );
            }
        }
        return retired.Values;
    }

    public PublishedFolder PublishedFolder => _publishedFolder ??= new PublishedFolder( World.Name.SharedDataFolder.AppendPart( StackLayout.PublishedFolderName ), createIfMissing: true )
    {
        LTSWorldsProvider = GetLTSWorldsProvider( World.Name )
    };

    async Task OnFixBuildAsync( IActivityMonitor monitor, FixBuildEventArgs e, CancellationToken cancellation )
    {
        if( e.ShouldPublish )
        {
            if( !await PublishAsync( monitor,
                                     World,
                                     _artifactHandler,
                                     _branchModel,
                                     e.FixWorkflow,
                                     e.KeepBranchOnSuccessfulPublish,
                                     _keepLocalReleaseAfterPublish,
                                     e.Results,
                                     cancellation ) )
            {
                e.SetFailed();
            }
            else
            {
                OnFixedProfiles( monitor, e.FixWorkflow, e.Results );
            }
        }

        static async Task<bool> PublishAsync( IActivityMonitor monitor,
                                              World world,
                                              ArtifactHandlerPlugin artifactHandler,
                                              BranchModelPlugin branchModel,
                                              FixWorkflow fixWorkflow,
                                              bool keepBranchOnSuccessfulPublish,
                                              bool keepLocalReleaseAfterPublish,
                                              ImmutableArray<BuildResult> results,
                                              CancellationToken cancel )
        {
            var packageSender = PackageSender.Create( monitor, artifactHandler, branchModel, world.StackRepository.SecretsStore );
            if( packageSender == null ) return false;

            var defaultBranchFailures = new DefaultBranchFailures();
            var publisher = new FixPublisher( packageSender, artifactHandler, branchModel.BranchNamespace.Root.Name, keepLocalReleaseAfterPublish, defaultBranchFailures );
            try
            {
                for( int i = 0; i < results.Length; i++ )
                {
                    var result = results[i];
                    var branchName = fixWorkflow.Targets[i].BranchName;
                    if( !await publisher.PublishAsync( monitor, result.Repo, branchName, result.Version, result.VersionTag, result.Content, cancel ).ConfigureAwait( false ) )
                    {
                        return false;
                    }
                }
            }
            finally
            {
                defaultBranchFailures.Warn( monitor );
            }
            bool stackPushed = PushStack( monitor, world );

            // Instead of complicating FixPublisher with this capability that makes sense only for a
            // successful fix publish, we implement this here as a post-operation: intermediate
            // publications (halted on error) always keep the already pushed remote branches. Only the
            // very last successful fix publish applies this default behavior.
            if( !keepBranchOnSuccessfulPublish )
            {
                // We ignore any errors here (they are only logged).
                for( int i = 0; i < results.Length; i++ )
                {
                    var r = results[i].Repo.GitRepository;
                    var b = r.Repository.Branches[fixWorkflow.Targets[i].BranchName];
                    if( b != null && LeaveFixBranch( monitor, r, b, branchModel.BranchNamespace.Root ) )
                    {
                        r.DeleteBranch( monitor, b, DeleteGitBranchMode.WithTrackedAndRemoteBranch );
                    }
                }
            }
            FixWorkflow.DeleteCurrent( monitor, world );
            return stackPushed;
        }

        // Git cannot delete the checked out branch, and a fix is worked on in its checked out branch: the root's "dev/" branch
        // (or the root when there's none) is checked out. Returns false when the "fix/" branch must be kept.
        static bool LeaveFixBranch( IActivityMonitor monitor, GitRepository git, LibGit2Sharp.Branch fix, BranchName root )
        {
            if( !fix.IsCurrentRepositoryHead ) return true;
            var target = git.Repository.Branches[root.DevName] ?? git.Repository.Branches[root.Name];
            if( target != null && !git.GetSimpleStatusInfo().IsDirty && git.Checkout( monitor, target ) )
            {
                return true;
            }
            var reason = target == null
                            ? $"there is no '{root.Name}' branch to check out"
                            : $"'{target.FriendlyName}' cannot be checked out (the working folder may have uncommitted changes)";
            monitor.Warn( $"""
                The fix is published but its branch '{fix.FriendlyName}' is kept in '{git.DisplayPath}': {reason}.
                Once another branch is checked out, '{fix.FriendlyName}' can be deleted (locally and from the remote).
                """ );
            return false;
        }
    }

    // The publication is done when the Stack is pushed: a Stack that cannot be pushed keeps its profiles locally
    // and the remotes don't describe what has been published. This is an error, not something to ignore.
    static bool PushStack( IActivityMonitor monitor, World world )
    {
        if( world.StackRepository.PushChanges( monitor ) ) return true;
        monitor.Error( "The publication is done but the Stack could not be pushed (see above): its published profiles are only local. Run 'ckli push --stack-only' to share them." );
        return false;
    }


    // A fix publishes versions that supersede the ones it fixes, and older profiles still carry those.
    // Such a profile is not rewritten - it records what was actually published - so the fix adds a
    // superseding profile beside each one, as if it had been built on the same day: same Major.Minor,
    // next free Patch. A deprecated profile is locked and gets none.
    //
    // The superseding profiles carry the World's current feeds, not their origin's: the fixed packages
    // have just been pushed to these.
    void OnFixedProfiles( IActivityMonitor monitor, FixWorkflow fixWorkflow, ImmutableArray<BuildResult> results )
    {
        var folder = PublishedFolder;
        ImmutableArray<PublishedProfile> created;
        // The publication has just read them successfully.
        if( !_artifactHandler.GetConfiguredNuGetFeeds( monitor, out var configuredFeeds ) )
        {
            monitor.Error( $"Unable to read the NuGet feeds: the published profiles superseded by the fix '{fixWorkflow}' are not created." );
            return;
        }
        var feeds = PackageSender.ToPublishedFeeds( configuredFeeds );
        try
        {
            // The fix build forbids a fix from changing its produced package identifiers, so the packages
            // to supersede are exactly the ones the fix produced, in the version being fixed.
            //
            // The key is the PackageInstance - identifier AND fixed version - rather than the identifier,
            // because one workflow can target two Major.Minor lines of the SAME repository: S1's
            // local_fix_Async carries "CKt-PerfectEvent fix/v0.2 -> v0.2.2" and "CKt-PerfectEvent
            // fix/v0.3 -> v0.3.3" at once, so CKt.PerfectEvent is superseded from 0.2.1 and from 0.3.2 in
            // the same pass. Two such targets cannot share a ToFixVersion, so Add's throw on a duplicate
            // key stays an invariant check rather than a case to handle.
            var fixedPackages = new Dictionary<PackageInstance, SVersion>();
            for( int i = 0; i < results.Length; i++ )
            {
                var target = fixWorkflow.Targets[i];
                foreach( var packageId in results[i].Content.Produced )
                {
                    fixedPackages.Add( new PackageInstance( packageId, target.ToFixVersion ), target.TargetVersion );
                }
            }
            created = folder.OnFixedPackages( fixedPackages, feeds );
            // OnFixedPackages read every file: an unreadable one has not been considered at all.
            foreach( var (version, error) in folder.LoadErrors )
            {
                monitor.Warn( $"Unable to read the profile 'v{version}': it may carry a fixed package.", error );
            }
            if( created.Length == 0 )
            {
                monitor.Trace( "No published profile carries any of the fixed packages." );
                return;
            }
            folder.Save();
        }
        catch( Exception ex )
        {
            // The publication is done and cannot be undone because the profiles could not be written.
            monitor.Error( $"While superseding the published profiles of the fix '{fixWorkflow}'.", ex );
            return;
        }
        var what = $"Added {created.Length} published profile(s) superseded by the fix of '{fixWorkflow}': "
                   + $"'{created.Select( p => p.Version.ToString() ).Concatenate( "', '" )}'.";
        monitor.Info( ScreenType.ScreenTag, what );
        World.StackRepository.GitRepository.Commit( monitor, what );
        PushStack( monitor, World );
    }

    // Before any build: a closed gate is known from the roadmap alone, and a regular build integrates the "dev/"
    // branches into their base branch before building them. Refusing after the builds would leave the base branches
    // moved (nothing pushed, but not what the developer left). The gate is computed again after the builds by
    // OnRoadmapBuildAsync: that one is the gate of the publication, this one only refuses early.
    void OnRoadmapBuilding( IActivityMonitor monitor, RoadmapBuildingEventArgs e )
    {
        if( !e.ShouldPublish ) return;
        var roadmap = e.Roadmap;
        Throw.DebugAssert( "Not raised by a --dry-run.", !roadmap.DryRun );
        Throw.DebugAssert( roadmap.PublishableStatus > PublishableStatus.None );
        if( roadmap.PublishableStatus is > PublishableStatus.AlreadyPublished and < PublishableStatus.BuildingPending )
        {
            var publish = PublishRoadmap.Create( monitor, roadmap, _versionTag );
            if( publish == null )
            {
                e.SetFailed();
            }
            else if( !publish.CanPublish )
            {
                DisplayVerdict( monitor, e.Screen, publish, e.RunTest );
                monitor.Error( $"Unable to publish: the profile of branch '{roadmap.Graph.BranchName}' would be incoherent. Nothing has been built." );
                e.SetFailed();
            }
        }
    }

    // The roadmap's rows show the tests of the direct releases, the required releases of the parent branches show
    // theirs: they are tested if they have never been (or with "--force-tests").
    void DisplayVerdict( IActivityMonitor monitor, IScreen screen, PublishRoadmap publish, bool? runTest )
    {
        // Nothing is published untested: a publication has no "--skip-tests".
        Throw.DebugAssert( runTest != false );
        var untestedRequired = runTest == true
                                ? null
                                : _build.GetUntestedReleases( monitor, GetRequiredReleases( publish ) )
                                        .Select( r => (r.Repo, r.Version) )
                                        .ToHashSet();
        Func<RepoReleaseInfo, TestStatus> testStatus = r => untestedRequired == null || untestedRequired.Contains( (r.Repo, r.Version) )
                                                              ? TestStatus.WillTest
                                                              : TestStatus.Tested;
        if( screen is JsonScreen json )
        {
            json.SetData( "publish", publish.ToJson( testStatus ) );
        }
        else
        {
            screen.Display( s => publish.ToRenderable( s, _branchModel.BranchNamespace, testStatus ) );
        }
    }

    /// <summary>
    /// Gets the local profile file of the World: "$Local/LocalProfile.json" for the default World,
    /// "$Local/@{LTS}/LocalProfile.json" for a Long Term Support one (see <see cref="StackLayout.GetLocalProfilePath"/>).
    /// <para>
    /// It is written after every successful build (see <see cref="WriteLocalProfile"/>) and never published.
    /// </para>
    /// </summary>
    public NormalizedPath LocalProfilePath => World.Name.LocalDataFolder.AppendPart( StackLayout.LocalProfileFileName );

    /// <summary>
    /// Gets the version of the local profile of a build: the build date, an exploratory branch name that marks it
    /// ("local" for the root branch, "{branch}-local" for the other ones) and a CI number that makes it unique:
    /// "2026.12.11-0.local.0.ci.0", "2026.12.11-0.alpha-local.0.ci.3", "2026.12.11-0.uc-local.0.ci.1" for "explo/uc".
    /// <para>
    /// A version names one content, as a published one does: a tool that identifies a profile by its version (the
    /// CK configurator) sees a rebuild as a new profile. The CI number is 0 for the first local profile of a date and a
    /// branch, the one of the <paramref name="previous"/> local profile plus one when it has the same date and branch.
    /// </para>
    /// <para>
    /// A local profile is never in a Published folder: its branch name only tells it apart from the published ones
    /// when they are side by side.
    /// </para>
    /// </summary>
    /// <param name="branch">The built branch.</param>
    /// <param name="buildDate">The build date (UTC).</param>
    /// <param name="previous">The version of the previous local profile, null when there is none (or it can't be read).</param>
    /// <returns>The local profile version.</returns>
    public static TimeVersion CreateLocalProfileVersion( BranchName branch, DateTime buildDate, TimeVersion? previous = null )
    {
        // The VersionBranchName is "" for the root branch, "alpha".."zulu" or "explo/{name}".
        var name = branch.VersionKind switch
        {
            CSVersionKind.Stable => "local",
            CSVersionKind.Exploratory => $"{branch.ExploratoryName}-local",
            _ => $"{branch.VersionBranchName}-local"
        };
        var v = TimeVersion.Create( DateOnly.FromDateTime( buildDate ) ).SetExploratoryName( name );
        // A previous local profile without CI number (CKli 0.70.0) is followed by 0.
        int ciNumber = previous != null && previous.Date == v.Date && previous.BranchName == v.BranchName
                        ? Math.Max( previous.CINumber + 1, 0 )
                        : 0;
        return v.SetCINumber( ciNumber );
    }

    // The version of the current local profile file, null when there is none or it can't be read.
    static TimeVersion? ReadLocalProfileVersion( IActivityMonitor monitor, NormalizedPath path )
    {
        if( !File.Exists( path ) ) return null;
        try
        {
            return PublishedProfile.Parse( File.ReadAllBytes( path ) ).Version;
        }
        catch( Exception ex )
        {
            monitor.Info( $"The previous local profile '{path}' can't be read: the new one starts a new sequence of versions.", ex );
            return null;
        }
    }

    // The local profile describes the World as it is built on this machine: it is written after every successful
    // build (CI or regular, a "--focus" one included), before a publication (that may fail). A failed build doesn't
    // raise the RoadmapBuild event: the file is left as it is. Writing it is never an error: the build succeeded.
    void WriteLocalProfile( IActivityMonitor monitor, RoadmapBuildEventArgs e )
    {
        var roadmap = e.Roadmap;
        Throw.DebugAssert( !roadmap.DryRun );
        var path = LocalProfilePath;
        try
        {
            if( !_artifactHandler.GetConfiguredNuGetFeeds( monitor, out var configuredFeeds ) )
            {
                monitor.Warn( $"Unable to read the NuGet feeds: the local profile '{path}' is not updated." );
                return;
            }
            // The local feed first: what has been built and not yet published. The World's feeds have the rest.
            var feeds = PackageSender.ToPublishedFeeds( configuredFeeds )
                                     .Insert( 0, new PublishedFeed( StackLayout.LocalFolderName, _artifactHandler.LocalNuGetPath.Path ) );
            var branch = roadmap.Graph.BranchName;
            // A World that never published has no Published folder (and nothing retired): a build doesn't create it.
            var previouslyRetired = _publishedFolder != null
                                    || Directory.Exists( World.Name.SharedDataFolder.AppendPart( StackLayout.PublishedFolderName ) )
                                        ? GetPreviouslyRetired( PublishedFolder, branch )
                                        : [];
            var profile = PublishedProfileBuilder.BuildLocalProfile( monitor,
                                                                     roadmap,
                                                                     World,
                                                                     CreateLocalProfileVersion( branch, e.BuildDate, ReadLocalProfileVersion( monitor, path ) ),
                                                                     feeds,
                                                                     _versionTag.TombstoneDetector,
                                                                     previouslyRetired );
            if( profile == null )
            {
                monitor.Warn( $"Unable to build the local profile: '{path}' is not updated." );
                return;
            }
            // Replaced atomically: a reader never sees a partial file.
            var temp = path + ".tmp";
            File.WriteAllBytes( temp, profile.ToUtf8Bytes() );
            File.Move( temp, path, overwrite: true );
            monitor.Info( $"Local profile '{profile}' written to '{path}': {profile.ProducedPackages.Count} produced package(s) from {profile.Repositories.Length} repository(ies)." );
        }
        catch( Exception ex )
        {
            monitor.Warn( $"While writing the local profile '{path}'.", ex );
        }
    }

    async Task OnRoadmapBuildAsync( IActivityMonitor monitor, RoadmapBuildEventArgs e, CancellationToken cancellation )
    {
        if( !e.Roadmap.DryRun )
        {
            WriteLocalProfile( monitor, e );
        }
        if( e.ShouldPublish )
        {
            var roadmap = e.Roadmap;
            Throw.DebugAssert( roadmap.PublishableStatus > PublishableStatus.None );
            if( roadmap.PublishableStatus is > PublishableStatus.AlreadyPublished and < PublishableStatus.BuildingPending )
            {
                var publish = PublishRoadmap.Create( e.Monitor, roadmap, _versionTag );
                if( publish != null )
                {
                    // Always displays the verdict (this is the only output of a --dry-run). Mirroring how a
                    // PublishableStatus.BuildingPending roadmap is handled, a --dry-run only reports: it is the real
                    // publication that fails when the gate is closed.
                    DisplayVerdict( monitor, e.Screen, publish, e.RunTest );
                    if( !roadmap.DryRun )
                    {
                        // A real run has already refused a closed gate before any build (OnRoadmapBuilding). The gate
                        // is computed again on the state after the builds: if it closed in between, this is the
                        // safety net, and the "dev/" branches are already integrated.
                        if( !publish.CanPublish )
                        {
                            monitor.Error( $"Unable to publish: the profile of branch '{roadmap.Graph.BranchName}' would be incoherent." );
                            e.SetFailed();
                            return;
                        }
                        // The publication is the irreversible step, so this is where the lock must still be held:
                        // the builds that just ran are local and harmless, pushing packages and version tags is
                        // not. A lease that could not be renewed while they ran stops the command here.
                        var lease = _build.PublishLease;
                        if( lease != null && !lease.KeepAlive( monitor ) )
                        {
                            monitor.Error( $"""
                                Unable to publish: this clone no longer holds '{lease.LockReference}'.
                                Another developer took it over while the builds were running, so what this
                                publication was computed from may have moved. Run the command again.
                                """ );
                            e.SetFailed();
                            return;
                        }
                        // Nothing is published untested: the releases that this roadmap did not build (they have
                        // been built before, possibly with "--skip-tests") run their tests now. The tests work in the
                        // Repos and never touch the Stack repository, which is what makes the concurrent renewal of
                        // the lease legal.
                        var tests = _build.EnsureTestedAsync( e.Monitor,
                                                              e.Context,
                                                              GetReleasesToTest( publish ),
                                                              forceTests: e.RunTest == true,
                                                              e.MaxDop,
                                                              cancellation );
                        if( !(lease != null
                                ? await lease.KeepAliveWhileAsync( monitor, tests ).ConfigureAwait( false )
                                : await tests.ConfigureAwait( false )) )
                        {
                            monitor.Error( "Unable to publish: the tests of a release failed. Nothing is published untested: fix them." );
                            e.SetFailed();
                            return;
                        }
                        var packageSender = PackageSender.Create( monitor, _artifactHandler, _branchModel, e.Context.SecretsStore );
                        if( packageSender == null )
                        {
                            e.SetFailed();
                            return;
                        }
                        var defaultBranchFailures = new DefaultBranchFailures();
                        var roadmapPublisher = new RoadmapPublisher( packageSender, _artifactHandler, _branchModel, _keepLocalReleaseAfterPublish, defaultBranchFailures );
                        var indirectPublisher = new IndirectPublisher( packageSender, _artifactHandler, _branchModel, _keepLocalReleaseAfterPublish, defaultBranchFailures );
                        // The profile is identified by a time based version that is free in the PublishedFolder: the
                        // branch that is published (and whether this is a CI build) places its file.
                        var publishedFolder = PublishedFolder;
                        var branch = roadmap.Graph.BranchName;
                        var profileVersion = publishedFolder.CreateNewProfileVersion( branch.VersionKind,
                                                                                      branch.ExploratoryName,
                                                                                      roadmap.IsCIBuild );
                        if( !await publish.PublishAsync( e.Monitor,
                                                         World,
                                                         profileVersion,
                                                         packageSender.PublishedFeeds,
                                                         _versionTag.TombstoneDetector,
                                                         GetPreviouslyRetired( publishedFolder, branch ),
                                                         roadmapPublisher,
                                                         indirectPublisher,
                                                         lease,
                                                         e.MaxDop,
                                                         cancellation ).ConfigureAwait( false ) )
                        {
                            defaultBranchFailures.Warn( monitor );
                            e.SetFailed();
                        }
                        else
                        {
                            // The publication is done: it cannot be undone because the profile file cannot be
                            // written. Such an error is logged and the publication remains a success.
                            try
                            {
                                publishedFolder.Add( publish.FinalProfile! );
                                // This publication supersedes the CI ones it follows on its branch (all of them
                                // when it is not a CI publication): they describe a state that no longer applies
                                // and would otherwise accumulate, one per CI build.
                                var superseded = publishedFolder.RemoveSupersededCIProfiles( profileVersion );
                                if( superseded.Length > 0 )
                                {
                                    monitor.Info( $"Removed {superseded.Length} superseded CI profile(s): '{superseded.Select( v => v.ToString() ).Concatenate( "', '" )}'." );
                                }
                                publishedFolder.Save();
                            }
                            catch( Exception ex )
                            {
                                monitor.Error( $"While saving the published profile '{profileVersion}'.", ex );
                            }
                            defaultBranchFailures.Warn( monitor );
                            if( !PushStack( monitor, World ) ) e.SetFailed();
                            // After a regular publication, the expired deprecations of the published repositories (of
                            // this branch) are cleaned: a failure is a warning (the cleanup is idempotent).
                            if( !roadmap.IsCIBuild ) await _versionTag.CleanupAfterPublishAsync( monitor,
                                                                        e.Context,
                                                                        roadmap.OrderedSolutions.ToDictionary( s => s.Repo, s => s.TargetVersion ),
                                                                        branch ).ConfigureAwait( false );
                        }
                    }
                }
            }
        }

    }

    // The releases that the publication carries but that the roadmap did not build: the direct ones that were
    // already built ("PublishRequired" solutions whose TestStatus is WillTest: never tested, or "--force-tests")
    // and the required releases from other branches. The ones the roadmap built ran their tests in this build:
    // they are not tested again, even with "--force-tests".
    static IEnumerable<BuildPlugin.ReleaseCommit> GetReleasesToTest( PublishRoadmap publish )
    {
        return publish.Roadmap.GetReleasesToTest().Concat( GetRequiredReleases( publish ) );
    }

    static IEnumerable<BuildPlugin.ReleaseCommit> GetRequiredReleases( PublishRoadmap publish )
    {
        return publish.Gate.RequiredPublications.Select( r => new BuildPlugin.ReleaseCommit( r.Repo, r.Version, r.TagCommit.Commit ) );
    }

}
