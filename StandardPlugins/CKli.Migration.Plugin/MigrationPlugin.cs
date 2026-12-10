using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Build.Plugin;
using CKli.Core;
using CKli.HotZone.Plugin;
using CKli.VersionTag.Plugin;

using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using LogLevel = CK.Core.LogLevel;

namespace CKli.Migration.Plugin;

/// <summary>
/// Very optional plugin. Contains temporary utlities.
/// </summary>
[CommandNamespace( "maintenance",
    """
    One-off conversions of repositories created under older CKli conventions. These commands are
    transient: they disappear with this plugin once no repository needs them anymore.
    """,
    Summary = "One-off conversions of repositories created under older CKli conventions.",
    HelpUrl = "https://github.com/CK-Build/CKli/blob/stable/StandardPlugins/CKli.Migration.Plugin/README.md#command" )]
[CommandNamespace( "maintenance migrate",
    """
    Converts a repository to the current CKli conventions: branch model, version tagging, build
    tooling and solution file format.
    """,
    Summary = "Converts a repository to the current CKli conventions.",
    HelpUrl = "https://github.com/CK-Build/CKli/blob/stable/StandardPlugins/CKli.Migration.Plugin/README.md#command" )]
public sealed class MigrationPlugin : PrimaryPluginBase
{
    readonly ArtifactHandlerPlugin _artifactHandler;
    readonly VersionTagPlugin _versionTag;
    readonly BranchModelPlugin _branchModel;
    readonly HotZonePlugin _hotZone;
    readonly BuildPlugin _build;

    /// <summary>
    /// Initializes a new migration plugin.
    /// </summary>
    /// <param name="primaryContext"></param>
    /// <param name="artifactHandler"></param>
    /// <param name="versionTag"></param>
    /// <param name="branchModel"></param>
    /// <param name="hotZone"></param>
    /// <param name="build"></param>
    public MigrationPlugin( PrimaryPluginContext primaryContext,
                            ArtifactHandlerPlugin artifactHandler,  
                            VersionTagPlugin versionTag,
                            BranchModelPlugin branchModel,
                            HotZonePlugin hotZone,
                            BuildPlugin build )
        : base( primaryContext )
    {
        _artifactHandler = artifactHandler;
        _versionTag = versionTag;
        _branchModel = branchModel;
        _hotZone = hotZone;
        hotZone.OnFixStart.Sync += OnFixStart;
        _build = build;
    }

    void OnFixStart( IActivityMonitor monitor, FixWorkflowStartEventArgs e )
    {
        // Skip restarts (done on the initial start).
        if( e.RestartingWorkflow )
        {
            return;
        } 
        using var _ = monitor.OpenInfo( "Applying Net8 migrations." );
        foreach( var target in e.Targets )
        {
            using( monitor.OpenInfo( $"On '{target}'." ) )
            {
                var repo = target.Repo;
                var b = repo.GitRepository.Repository.Branches[target.BranchName];
                Throw.CheckState( "The branch necessarily exists.", b != null );
                if( repo.GitRepository.Checkout( monitor, b )
                    && RemoveRepositoryInfoAndCodeCakeBuilderAndSlnx( monitor, repo ) )
                {
                    repo.GitRepository.Commit( monitor, "Net8 migration applied." );
                }
                else
                {
                    monitor.Error( $"Error while normalizing files and folders for '{repo.DisplayPath}/{target.BranchName}'." );
                }
            }
        }
    }

    /// <summary>
    /// Implement migration from Net8 to Net10.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The current environment (the current directory selects the repositories).</param>
    /// <param name="all">True to consider all the Repos of the World regardless of the current directory.</param>
    /// <param name="hardResetAll">True to delete all the working folders first. This implies <paramref name="all"/>.</param>
    /// <param name="restoreRemotes">True to restore the selected repositories from their remote.</param>
    /// <returns></returns>
    [Description( "[Folders] Migrate Net8 stack." )]
    [CommandPath( "maintenance migrate net8" )]
    public bool MigrateNet8( IActivityMonitor monitor,
                             CKliEnv context,
                             [Description( "Consider all the Repos of the current World (even if current path is in a Repo)." )]
                             bool all = false,
                             [Description( "Deletes all the working folders before migrating: they are cloned again from their remote. Implies --all." )]
                             bool hardResetAll = false,
                             [Description( "Discards the local work: restores the 'develop' branch from its remote, drops the local only version tags and empties the local NuGet and Assets folders." )]
                             bool restoreRemotes = false )
    {
        if( hardResetAll )
        {
            // Deleting every working folder is necessarily World wide: once the folders are gone, the
            // current directory cannot select anything (it may be one of the folders being deleted).
            all = true;
            using( monitor.OpenInfo( "Deleting all existing repo." ) )
            {
                foreach( var f in Directory.EnumerateDirectories( World.Name.WorldRoot ) )
                {
                    if( Path.GetFileName( f ) != StackRepository.PublicStackName )
                    {
                        if( !FileHelper.DeleteFolder( monitor, f ) )
                        {
                            return false;
                        }
                    }
                }
            }
        }
        // This will fix the layout by re-cloning the repos.
        var repos = all
                        ? World.GetAllDefinedRepo( monitor )
                        : World.GetAllDefinedRepo( monitor, context.CurrentDirectory, allowEmpty: false );
        if( repos == null ) return false;

        if( restoreRemotes )
        {
            foreach( var r in repos )
            {
                // Removes the local "develop" to restore it on its remote.
                if( r.GitRepository.CurrentBranchName == "develop" )
                {
                    r.GitRepository.FullCheckout( monitor, "master" );
                }
                r.GitRepository.Repository.Branches.Remove( "develop" );
                if( !r.GitRepository.FetchRemoteBranch( monitor, "develop", withTags: false, out var develop ) || develop == null )
                {
                    return false; 
                }
                r.GitRepository.Checkout( monitor, develop );

                r.GitRepository.Repository.Branches.Remove( "stable" );
                r.GitRepository.Repository.Branches.Remove( "dev/stable" );
                if( !r.GitRepository.GetDiffTags( monitor, out var diff ) )
                {
                    return false; 
                }
                // Deletes all local only version tags.
                var localOnlyTags = diff.Entries.SelectMany( e => e.Tags )
                                                                  .Where( t => t.Diff == GitTagInfo.TagDiff.LocalOnly && t.CanonicalName != "refs/tags/ckli-repo" )
                                                                  .Select( t => SVersion.ParseNoThrow( t.CanonicalName.Substring( 10 ) ) )
                                                                  .Where( v => v.IsValid );
                foreach( var localVersion in localOnlyTags )
                {
                    if( !_versionTag.DestroyLocalRelease( monitor, r, localVersion ) )
                    {
                        return false; 
                    }
                }

                if( !FileHelper.DeleteFolder( monitor, _artifactHandler.LocalNuGetPath ) )
                {
                    return false;
                }
                Directory.CreateDirectory( _artifactHandler.LocalNuGetPath );
                if( !FileHelper.DeleteFolder( monitor, _artifactHandler.LocalAssetsPath ) )
                {
                    return false;
                }
                Directory.CreateDirectory( _artifactHandler.LocalAssetsPath );
            }
        }

        #region Work on master => "stable" branch model. This is idempotent.
        // Even if we already ran this once, the following check is not useless:
        // if we want to recompute the MinVersion, we need the RepositoryInfo.xml.
        if( !CheckoutMasterIfItExistsAndFetchTags( monitor, repos ) ) return false;

        // We must computed the MinVersion before removing the RepositoryInfo.xml
        // (so before switching to "stable" if it has already been created).
        // (This is done only on Repo that has a "master" branch.)
        InitializeInfVersionFromMaster( monitor, repos, _versionTag );

        // Ensure the stable branch and checkout: head is now "stable".
        foreach( var repo in repos )
        {
            var stable = repo.GitRepository.EnsureBranch( monitor, _branchModel.BranchNamespace.Root.Name );
            Commands.Checkout( repo.GitRepository.Repository, stable );
        }

        // Here we should also update the Directory.Build.props...
        if( !RemoveRepositoryInfoAndCodeCakeBuilderAndSlnx( monitor, repos ) ) return false;

        bool success = true;
        foreach( var repo in repos )
        {
            // This does nothing when no change (no new commit).
            success &= repo.GitRepository.Commit( monitor,
                                                  "Initialize stable branch with slnx and no RepositoryInfo.xml nor CodeCakeBuilder.",
                                                  CommitBehavior.CreateNewCommit ) is not CommitResult.Error;
        }
        // We are ready to work... Still in Net8 but on stable branch.
        #endregion 

        // Now consider the "dev/stable" branch. If the "develop" branch is ahead from "master" then we ensure
        // that the "dev/stable" branch exists and merge "develop" into "dev/stable".

        foreach( var repo in repos )
        {
            var branchInfo = _branchModel.Get( monitor, repo );
            var stable = branchInfo.Root;
            Throw.DebugAssert( "We have ensured it above.", stable.GitBranch != null );

            // We always ensure the "dev/stable". It may be useless (will appear in issue but for the
            // migration, we want the post migration state to be on "dev/stable". 
            stable.EnsureDevBranch();

            var develop = repo.GitRepository.GetBranch( monitor, "develop", missingLocalAndRemote: LogLevel.Warn );
            if( develop != null )
            {
                var master = repo.GitRepository.Repository.Branches["master"];
                var div = repo.GitRepository.Repository.ObjectDatabase.CalculateHistoryDivergence( develop.Tip, master.Tip );
                if( !div.AheadBy.HasValue )
                {
                    monitor.Error( $"'{repo.DisplayPath}': The 'develop' branch should be based on 'master'." );
                    success = false;
                }
                else 
                {
                    Throw.DebugAssert( div.AheadBy.HasValue );
                    if( div.AheadBy.Value > 0 )
                    {
                        // develop is ahead master: we must integrate "develop" into "dev/stable".
                        // 1 - We have ensured the "dev/" above.
                        // 2 - We synchronize "stable" into its "dev/" if necessary.
                        // 3 - We merge "develop" into the "dev/stable".
                        if( !stable.SynchronizeDevBranch( monitor )
                            || BranchLink.IntegrateMerge( monitor, repo.GitRepository, develop, stable.GitDevBranch, removeBranch: false ) == null )
                        {
                            success = false;
                        }
                    }
                }
            }
            Commands.Checkout( repo.GitRepository.Repository, stable.BranchName.DevName );
        }


        return success;
    }

    static bool CheckoutMasterIfItExistsAndFetchTags( IActivityMonitor monitor, IReadOnlyList<Repo> repos )
    {
        bool success = true;
        foreach( var repo in repos )
        {
            // When the repository is a new one, then there's no master.
            if( repo.GitRepository.FetchRemoteBranches( monitor, withTags: false, prune: false ) )
            {
                var master = repo.GitRepository.GetBranch( monitor, "master", LogLevel.Info );
                if( master != null )
                {
                    success &= repo.GitRepository.Checkout( monitor, master );
                }
            }
            else
            {
                success = false;
            }
            // Regardless of whether a master branch exists or not, we (safely) fetch the tags.
            success &= repo.GitRepository.FetchTags( monitor );
        }
        return success;
    }

    // Every step of the normalization touches the ".slnx" that the step before it just wrote, and on
    // Windows the file handle of a process that has already exited can outlive it by a moment: "dotnet
    // sln remove" then reports "The process cannot access the file ... because it is being used by
    // another process", and a whole "ckli fix start" fails on a race that a second attempt would win.
    //
    // Retrying is safe because each step is idempotent: "sln migrate" regenerates the ".slnx", "sln
    // remove" answers "could not be found" (and 0) once the project is gone, and the ".slnx" edit removes
    // elements that are already absent. The shape - 5 tries, 100ms apart - is FileHelper's, which has
    // always done this for its own deletions.
    //
    // The retries are warnings on purpose: FixStartAsync fails the workflow start on any error LOGGED
    // during the event, so an attempt that is going to be retried must not log one. Only giving up does.
    const int _retryCount = 5;
    const int _retryDelayMs = 100;

    static bool Retry( IActivityMonitor monitor, string what, Func<bool> action )
    {
        for( int tryCount = 1; ; ++tryCount )
        {
            string reason;
            try
            {
                if( action() ) return true;
                reason = "it failed";
            }
            catch( Exception ex )
            {
                reason = ex.Message;
            }
            if( tryCount > _retryCount )
            {
                monitor.Error( $"{what}: {reason}. Giving up after {tryCount} attempts." );
                return false;
            }
            monitor.Warn( $"{what}: {reason}. Retrying ({tryCount}/{_retryCount})." );
            Thread.Sleep( _retryDelayMs );
        }
    }

    static bool RemoveRepositoryInfoAndCodeCakeBuilderAndSlnx( IActivityMonitor monitor, IReadOnlyList<Repo> repos )
    {
        bool success = true;
        foreach( var repo in repos )
        {
            success &= RemoveRepositoryInfoAndCodeCakeBuilderAndSlnx( monitor, repo );
        }
        return success;
    }

    static bool RemoveRepositoryInfoAndCodeCakeBuilderAndSlnx( IActivityMonitor monitor, Repo repo )
    {
        bool success = true;

        var repoXml = repo.WorkingFolder.AppendPart( "RepositoryInfo.xml" );
        success &= FileHelper.DeleteFile( monitor, repoXml );

        var appveyor = repo.WorkingFolder.AppendPart( "appveyor.yml" );
        success &= FileHelper.DeleteFile( monitor, appveyor );

        var slnPath = repo.WorkingFolder.AppendPart( repo.WorkingFolder.LastPart + ".sln" );
        var slnxPath = slnPath + 'x';
        if( File.Exists( slnPath ) )
        {
            if( Retry( monitor, $"'dotnet sln migrate' in '{repo.DisplayPath}'",
                       () => ProcessRunner.RunProcess( monitor.ParallelLogger, "dotnet", "sln migrate", repo.WorkingFolder ) == 0 ) )
            {
                FileHelper.DeleteFile( monitor, slnPath );
            }
            else
            {
                success = false;
            }
            // Idempotent but to avoid useless call, do this only when a sln has been found.
            success &= Retry( monitor, $"'dotnet sln remove CodeCakeBuilder' in '{repo.DisplayPath}'",
                              () => ProcessRunner.RunProcess( monitor.ParallelLogger,
                                                              "dotnet",
                                                              "sln remove CodeCakeBuilder/CodeCakeBuilder.csproj",
                                                              repo.WorkingFolder ) == 0 );
        }
        var ccbPath = repo.WorkingFolder.AppendPart( "CodeCakeBuilder" );
        success &= FileHelper.DeleteFolder( monitor, ccbPath );

        // Remove legacy Common/SharedKey.snk if it exists.
        success &= Retry( monitor, $"Updating '{slnxPath}'", () =>
        {
            var d = XDocument.Load( slnxPath );
            d.Root!.Descendants( "File" ).Where( e => e.Attribute( "Path" )?.Value == "RepositoryInfo.xml"
                                                     || e.Attribute( "Path" )?.Value == "Common/SharedKey.snk" ).Remove();
            XmlHelper.SafeSave( d, slnxPath );
            return true;
        } );

        var nugetConfigPath = repo.WorkingFolder.AppendPart( "nuget.config" );
        if( File.Exists( nugetConfigPath ) )
        {
            var nuget = NuGetHelper.GetConfigurationRoot( monitor, nugetConfigPath );
            if( nuget == null ) return false;

            // This doesn't remove the "local-feed" (that shouldn't exist) but initializes
            // the <packageSourceMapping> from the existing <packageSources>.
            if( !NuGetHelper.SetOrRemoveNuGetSource( monitor, nuget, "local-feed", null ) )
            {
                return false;
            }
            XmlHelper.SafeSave( nuget.Document!, nugetConfigPath );
        }

        // Loads and saves the .csproj, .props and .targets to "normalize" them (no Xml declaration, no BOM)
        // once for all.
        foreach( var f in Directory.EnumerateFiles( repo.WorkingFolder, "*", SearchOption.AllDirectories ) )
        {
            var ext = Path.GetExtension( f );
            if( ext == ".csproj" || ext == ".props" || ext == ".targets" )
            {
                try
                {
                    XmlHelper.SafeSave( XDocument.Load( f, LoadOptions.PreserveWhitespace ), f );
                }
                catch { }
            }
        }
        return success;
    }

    static void InitializeInfVersionFromMaster( IActivityMonitor monitor, IReadOnlyList<Repo> repos, VersionTagPlugin versionTag )
    {
        // Net8 specifics: we must compute the InfVersion because we are not coming from the current
        // model where the InfVersion is computed when a LTS is created.
        //
        // ==> See VersionTagPlugin.ComputeRepoLTSVersions
        //
        // Once the Net8 -> Net10 migration is done (and the LTS for Net8 exists), we won't need this.

        // To "infer" the InfVersion:
        // - The current "master/Repository.xml" file may contain a <SimpleGitVersion StartingVersion="">
        // - if master-Net6 exists, the first version tag on or below gives us the last Net6 version.
        // If both exists, we take the biggest one.
        //

        // This code has been written AND executed on the CK stack when InfVersion was MinVersion.
        // The code below has been rewritten to map the MinVersion (that was defined/"rounded" as a stable version) to
        // the InfVersion by considering the "MinVersion-0" prerelease version.

        var details = new StringBuilder( "Computing MinVersion." );
        foreach( var repo in repos )
        {
            details.AppendLine( repo.DisplayPath );
            if( repo.GitRepository.CurrentBranchName != "master" )
            {
                details.AppendLine( "no master branch => skipped." );
            }
            else
            {
                SVersion? vB = null;
                var bStartNet6 = repo.GitRepository.GetBranch( monitor, "master-Net6" );
                if( bStartNet6 != null )
                {
                    var d = repo.GitRepository.Repository.Describe( bStartNet6.Tip, new DescribeOptions { Strategy = DescribeStrategy.Tags } );
                    vB = SVersion.ParseNoThrow( d );
                    details.AppendLine( $"[B] - {d} - {vB}" );
                    if( vB.IsValid ) vB = SVersion.Create( vB.Major, vB.Minor, vB.Patch + 1 );
                    else vB = null;
                }
                SVersion? vX = null;
                var file = repo.WorkingFolder.AppendPart( "RepositoryInfo.xml" );
                if( File.Exists( file ) )
                {
                    var d = XDocument.Load( file ).Root?
                                         .Element( "SimpleGitVersion" )?
                                         .Attribute( "StartingVersion" )?
                                         .Value;
                    vX = SVersion.ParseNoThrow( d );
                    details.AppendLine( $"[X] - {d} - {vX}" );
                    if( vX.IsValid ) vX = SVersion.Create( vX.Major, vX.Minor, vX.Patch );
                    else vX = null;
                }
                SVersion? min = vB;
                if( vX > vB ) min = vX;

                if( min == null ) min = SVersion.Create( 0, 0, 0 );

                // MinVersion to InfVersion projection:
                SVersion? inf = min.Major == 0 && min.Minor == 0 && min.Patch == 0
                                    ? null
                                    : SVersion.Create( min.Major, min.Minor, min.Patch, "0" );

                details.AppendLine( $"==> min = {min}, InfVersion = '{inf}'" );

                versionTag.SetInfVersion( monitor, repo, inf );
            }
        }
        monitor.Info( details.ToString() );
    }
}
