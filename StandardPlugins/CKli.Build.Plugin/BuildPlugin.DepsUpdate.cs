using CK.Core;
using CK.Packaging.Abstractions;
using CKli.BranchModel.Plugin;
using CKli.Core;
using CKli.ShallowSolution.Plugin;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.Build.Plugin;

public sealed partial class BuildPlugin
{
    const string _dDepsAll = "Consider all the Repos, not only the current repositories.";
    const string _dDepsNarrow = "Keep the update to the current repositories and their upstreams: don't bring the downstreams of an updated repository in.";
    const string _dDepsNoFetch = "Don't fetch the repositories first. The analysis is then only as fresh as the last fetch.";
    const string _dDepsMaxDop = "Limits the parallelism when fetching the repositories. Unbounded by default.";
    const string _dDepsCI = "Consider the CI published profiles of the World References.";
    const string _dDepsWithNuGet = "Let the World's NuGet feeds answer the package identifiers no World Reference anchors. Without this, no feed is ever queried.";
    const string _dDepsPrerelease = "Consider the prerelease versions of the feeds even on the root branch. Requires --with-nuget.";
    const string _dDepsStable = "Consider only the stable versions of the feeds. Requires --with-nuget.";
    const string _dDepsAllowDowngrade = "Apply the updates that move a version down (a Reference or a <Packages> bound may sit lower than what this World references).";
    const string _dDepsByRepo = "Group the report by repository instead of by package: each repository and the upgrades it receives, with its pivot marker.";

    /// <summary>
    /// Analyzes the external dependencies of a World and reports the upgrades that would align them.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The command context.</param>
    /// <param name="branch">The branch to consider.</param>
    /// <param name="all">True to consider all the Repos.</param>
    /// <param name="narrow">True to exclude the downstreams of an updated repository.</param>
    /// <param name="noFetch">True to skip the fetch.</param>
    /// <param name="maxDop">Maximal degree of parallelism of the fetch. Null or 0 is unbounded.</param>
    /// <param name="ci">True to consider the CI published profiles of the References.</param>
    /// <param name="withNuGet">True to let the feeds answer the identifiers no World Reference anchors.</param>
    /// <param name="prerelease">True to consider the prereleases of the feeds.</param>
    /// <param name="stable">True to consider only the stable versions of the feeds.</param>
    /// <param name="allowDowngrade">True to apply the updates that move a version down.</param>
    /// <param name="byRepo">True to group the report by repository instead of by package.</param>
    /// <param name="dryRun">True to only display the upgrades.</param>
    /// <returns>True on success, false on error.</returns>
    [Description( """
        [Folders] Aligns the external package dependencies of a World on the versions its World References publish.
        The World References are the only source: use --with-nuget to also align the identifiers none of them
        anchors on the greatest version the World's NuGet feeds offer.
        The repositories are updated on their "dev/" branch, which is created when it doesn't exist yet.
        Use --dry-run to only report what would be updated.
        """ )]
    [CommandPath( "deps update" )]
    public async Task<bool> DepsUpdateAsync( IActivityMonitor monitor,
                                             CKliEnv context,
                                             [Description( _dBranch )]
                                             [OptionName( _oBranch )]
                                             string? branch = null,
                                             [Description( _dDepsMaxDop )]
                                             string? maxDop = null,
                                             [Description( _dDepsAll )]
                                             bool all = false,
                                             [Description( _dDepsNarrow )]
                                             bool narrow = false,
                                             [Description( _dDepsNoFetch )]
                                             bool noFetch = false,
                                             [Description( _dDepsCI )]
                                             bool ci = false,
                                             [Description( _dDepsWithNuGet )]
                                             [OptionName( "--with-nuget" )]
                                             bool withNuGet = false,
                                             [Description( _dDepsPrerelease )]
                                             bool prerelease = false,
                                             [Description( _dDepsStable )]
                                             bool stable = false,
                                             [Description( _dDepsAllowDowngrade )]
                                             bool allowDowngrade = false,
                                             [Description( _dDepsByRepo )]
                                             [OptionName( "--by-repo" )]
                                             bool byRepo = false,
                                             [Description( "Only display the upgrades." )]
                                             [OptionName( _oDryRun )]
                                             bool dryRun = false,
                                             [Description( JsonScreen.FlagDescription )]
                                             bool json = false )
    {
        if( !context.CheckJsonFlag( monitor, json, out var jsonScreen ) )
        {
            return false;
        }
        if( stable && prerelease )
        {
            monitor.Error( "--stable and --prerelease are exclusive." );
            return false;
        }
        // Both only filter what a feed offers: accepting them without --with-nuget would silently do nothing.
        if( !withNuGet && (stable || prerelease) )
        {
            monitor.Error( $"--{(stable ? "stable" : "prerelease")} only filters the versions the NuGet feeds offer: --with-nuget must be specified." );
            return false;
        }
        // Same as for --stable/--prerelease above: --max-dop only bounds the fetch, so accepting it
        // together with --no-fetch would silently do nothing.
        if( noFetch && maxDop != null )
        {
            monitor.Error( "--max-dop only bounds the fetch: it cannot be used with --no-fetch." );
            return false;
        }
        // Same semantics as "ckli fetch": the default 0 is unbounded, an explicit value is at least 1.
        if( !ParseInteger( monitor, "--max-dop", maxDop, out int vMaxDop, defaultValue: 0, minValue: 1 ) )
        {
            return false;
        }
        var cancellation = PrimaryPluginContext.Cancellation;
        // The World must be coherent before anything is computed: no repository dirty (a commit would sweep
        // uncommitted work in), no version tag issue and no branch model issue. This is refused, never healed.
        if( !_hotZone.CheckBasicPreconditions( monitor, "updating the dependencies", out var allRepos ) )
        {
            return false;
        }
        // Consider the repositories selected by the current path as the Pivots.
        var pivots = all
                        ? allRepos
                        : World.GetAllDefinedRepo( monitor, context.CurrentDirectory, allowEmpty: false );
        if( pivots == null ) return false;

        // This command is online by design: it reads the World References over http (and, with --with-nuget,
        // asks every feed for the versions it offers). Being stale about our own repositories while being
        // fresh about the outside world makes no sense, and it is what makes the divergence check below mean
        // anything.
        if( !noFetch && !await FetchAllAsync( monitor, allRepos, vMaxDop, cancellation ).ConfigureAwait( false ) )
        {
            return false;
        }
        if( !CheckNoRemoteDivergence( monitor, allRepos ) )
        {
            return false;
        }
        var branchName = ResolveBranchName( monitor, pivots, branch );
        if( branchName == null ) return false;

        var graph = _hotZone.GetHotGraph( monitor, branchName, isCIBuild: false, pivots );
        if( graph == null ) return false;

        var options = new UpgradeMap.Options( Narrow: narrow,
                                              ConsiderCI: ci,
                                              UseFeeds: withNuGet,
                                              StableOnly: stable || (!prerelease && branchName.IsRoot) );
        var map = await UpgradeMap.CreateAsync( monitor, context, World, graph, _versionTag, _artifactHandler, options, cancellation )
                                  .ConfigureAwait( false );
        if( map == null ) return false;

        if( jsonScreen != null )
        {
            // "--by-repo" is a display option: the JSON is by repository and lists every target.
            jsonScreen.SetData( "deps", ToJson( map ) );
            jsonScreen.SetData( "applied", false );
        }
        else
        {
            DisplayUpgrades( monitor, context, map, byRepo );
        }
        if( !dryRun )
        {
            if( !Apply( monitor, context, map, branchName, allowDowngrade ) ) return false;
            jsonScreen?.SetData( "applied", !map.IsEmpty );
        }
        return RecordReferenceProfiles( monitor, map, branchName, dryRun );
    }

    // Writes the upgrades: the participants come upstream first (Upgrades is ordered by the solutions'
    // OrderedIndex). Everything here is repo-local.
    // The "$configurator":Version of the root configuration file (CKonfFile) of the pivots is written too, in the same
    // commit as the package versions, also when no package moves (see UpdateConfiguratorKey).
    bool Apply( IActivityMonitor monitor, CKliEnv context, UpgradeMap map, BranchName branchName, bool allowDowngrade )
    {
        var keyUpdates = GetConfiguratorKeyUpdates( monitor, map, branchName );
        if( keyUpdates == null ) return false;
        if( map.IsEmpty )
        {
            return ApplyConfiguratorKeyUpdates( monitor, context, map, branchName, keyUpdates );
        }
        if( map.DowngradeCount > 0 && !allowDowngrade )
        {
            monitor.Error( $"""
                {map.DowngradeCount} of these {map.UpgradeCount} updates move a version DOWN (▼ above). A World Reference
                or a <Packages> bound may legitimately sit lower than what this World references - alignment is the
                point - but this is not applied unless --allow-downgrade is specified.
                """ );
            return false;
        }
        using( monitor.OpenInfo( $"Updating {map.Upgrades.Length} repositories on branch '{branchName}'." ) )
        {
            foreach( var r in map.Upgrades )
            {
                var repo = r.Repo;
                using( monitor.OpenInfo( $"Updating {r.Upgrades.Length} package(s) in '{repo.DisplayPath}'." ) )
                {
                    // The branch we analyzed: not necessarily the solution's own one, which is the closest
                    // existing branch when this repository doesn't have it yet.
                    var b = r.Solution.BranchInfo.Branches[branchName.Index];
                    // EnsureExists creates it at GetStartCommit: the very commit whose content has been
                    // analyzed. Synchronize is deliberately NOT called - a stale World has been refused,
                    // so there is nothing for it to do, and it is the only step that could move a tip
                    // away from what this report describes.
                    if( !b.Exists && !b.EnsureExists( monitor ) ) return false;
                    b.EnsureDevBranch();
                    // Development always takes place in the "dev/" branch.
                    if( !repo.GitRepository.Checkout( monitor, b.GitDevBranch ) ) return false;

                    var mapping = new PackageMapper();
                    foreach( var u in r.Upgrades )
                    {
                        // An exact mapping: only the version this repository actually references is rewritten.
                        mapping.Add( u.Current.PackageId, u.Current.Version, u.Target );
                    }
                    var updated = new PackageMapper();
                    if( !_solutionPlugin.UpdatePackages( monitor, repo, mapping, updated ) ) return false;
                    if( updated.Count != r.Upgrades.Length )
                    {
                        monitor.Warn( $"""
                            Expected {r.Upgrades.Length} package(s) to be updated in '{repo.DisplayPath}' but {updated.Count} were:
                            a reference may be centrally managed in a file this update doesn't reach.
                            """ );
                    }
                    if( keyUpdates.Remove( repo ) && !UpdateConfiguratorKey( monitor, map, repo ) ) return false;
                    if( !b.Commit( monitor, CreateCommitMessage( r ) ) ) return false;
                }
            }
        }
        if( !ApplyConfiguratorKeyUpdates( monitor, context, map, branchName, keyUpdates ) ) return false;
        if( context.Screen is not JsonScreen )
        {
            context.Screen.Display( context.Screen.ScreenType.Text( $"""
                Updated {map.UpgradeCount} package(s) in {map.Upgrades.Length} repositories on '{branchName.DevName}'.
                Run 'ckli build' to rebuild them.
                """ ) );
        }
        return true;
    }

    // The pivots whose root configuration file's "$configurator" designates a World Reference and doesn't name the
    // profile chosen for it. The content is the one that has been analyzed: the "dev/" branch, the branch, or the
    // commit the branch will be created at. A repository that has both a ckonf.jsonc and a ckonf.json is an error.
    HashSet<Repo>? GetConfiguratorKeyUpdates( IActivityMonitor monitor, UpgradeMap map, BranchName branchName )
    {
        var result = new HashSet<Repo>();
        if( map.ReferenceProfiles.Length == 0 ) return result;
        foreach( var s in map.Graph.Solutions )
        {
            // Without pivots (--all), every solution is considered (IsPivot is false then).
            if( map.Graph.HasPivots && !s.IsPivot ) continue;
            var b = s.BranchInfo.Branches[branchName.Index];
            var commit = b.GitDevBranch?.Tip ?? b.GitBranch?.Tip ?? b.GetStartCommit( monitor );
            if( commit == null ) return null;
            if( !TryGetConfiguratorFile( monitor, s.Repo, commit, out var fileName, out var blob ) ) return null;
            if( blob == null ) continue;
            if( GetConfiguratorKeyUpdate( monitor, map, s.Repo, fileName!, ReadBlob( blob ) ) != null )
            {
                result.Add( s.Repo );
            }
        }
        return result;
    }

    static byte[] ReadBlob( LibGit2Sharp.Blob blob )
    {
        using var stream = blob.GetContentStream();
        using var buffer = new System.IO.MemoryStream();
        stream.CopyTo( buffer );
        return buffer.ToArray();
    }

    // The repositories whose only change is their "$configurator":Version.
    bool ApplyConfiguratorKeyUpdates( IActivityMonitor monitor, CKliEnv context, UpgradeMap map, BranchName branchName, HashSet<Repo> keyUpdates )
    {
        foreach( var s in map.Graph.Solutions )
        {
            if( !keyUpdates.Contains( s.Repo ) ) continue;
            var b = s.BranchInfo.Branches[branchName.Index];
            if( !b.Exists && !b.EnsureExists( monitor ) ) return false;
            b.EnsureDevBranch();
            if( !s.Repo.GitRepository.Checkout( monitor, b.GitDevBranch ) ) return false;
            if( !UpdateConfiguratorKey( monitor, map, s.Repo ) ) return false;
            if( !b.Commit( monitor, $"chore: the \"$configurator\" of {CKonfFile.FileName} names the aligned profile." ) ) return false;
        }
        if( keyUpdates.Count > 0 && context.Screen is not JsonScreen )
        {
            context.Screen.Display( context.Screen.ScreenType.Text( $"Updated the \"$configurator\" Version of {CKonfFile.FileName} in {keyUpdates.Count} repositories on '{branchName.DevName}'." ) );
        }
        return true;
    }

    // Updates the working folder's configuration file of a repository (checked out on the "dev/" branch). A writer
    // moves the file (CKonfFile.Write): a ckonf.json is rewritten as a ckonf.jsonc, the commit renames it.
    static bool UpdateConfiguratorKey( IActivityMonitor monitor, UpgradeMap map, Repo repo )
    {
        try
        {
            if( !CKonfFile.TryFind( repo.WorkingFolder, out var path, out var error ) )
            {
                monitor.Error( $"Repository '{repo.DisplayPath}': {error}" );
                return false;
            }
            if( path == null ) return true;
            var content = System.IO.File.ReadAllBytes( path );
            var updated = GetConfiguratorKeyUpdate( monitor, map, repo, System.IO.Path.GetFileName( path ), content );
            if( updated != null ) CKonfFile.Write( repo.WorkingFolder, updated );
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"While updating the {CKonfFile.FileName} of '{repo.DisplayPath}'.", ex );
            return false;
        }
    }

    // A1: the "$configurator":Version of a configuration file whose World is a World Reference names the profile
    // chosen for that reference. Returns the new content when it must change, null otherwise.
    static byte[]? GetConfiguratorKeyUpdate( IActivityMonitor monitor, UpgradeMap map, Repo repo, string fileName, byte[] content )
    {
        var key = ConfiguratorKey.Read( content );
        if( key == null ) return null;
        foreach( var (r, p) in map.ReferenceProfiles )
        {
            if( !key.Designates( r ) ) continue;
            var version = p.Version.ToString();
            if( key.Version == version ) return null;
            monitor.Info( $"'{repo.DisplayPath}/{fileName}': \"$configurator\" Version '{version}'{(key.Version != null ? $" (was '{key.Version}')" : "")}." );
            return key.SetVersion( content, version );
        }
        return null;
    }

    // The JSON counterpart of DisplayUpgrades:
    // {
    //   "branch": "stable",
    //   "narrow": false,
    //   "upgradeCount": 2,
    //   "downgradeCount": 0,
    //   "repos": [ { "repo": "X-Core", "isPivot": true, "needsBranch": false,
    //                "upgrades": [ { "packageId": "Y", "current": "1.0.0", "target": "1.1.0", "isDowngrade": false, "origin": "..." } ] } ],
    //   "targets": [ { "packageId": "Y", "version": "1.1.0", "state": "Bound", "origin": "...", "bound": "1.0.0[Stable]" } ]
    // }
    // The "targets" carry the blocked (state "Conflict") and held back (state "OutOfBound") packages.
    static JsonObject ToJson( UpgradeMap map )
    {
        return new JsonObject
        {
            ["branch"] = map.Graph.BranchName.Name,
            ["narrow"] = map.AnalysisOptions.Narrow,
            ["upgradeCount"] = map.UpgradeCount,
            ["downgradeCount"] = map.DowngradeCount,
            ["repos"] = new JsonArray( map.Upgrades.Select( r => (JsonNode)new JsonObject
            {
                ["repo"] = r.Repo.DisplayPath.Path,
                ["isPivot"] = r.Solution.IsPivot,
                ["needsBranch"] = r.NeedsBranch,
                ["upgrades"] = new JsonArray( r.Upgrades.Select( u => (JsonNode)new JsonObject
                {
                    ["packageId"] = u.Current.PackageId,
                    ["current"] = u.Current.Version.ToString(),
                    ["target"] = u.Target.ToString(),
                    ["isDowngrade"] = u.IsDowngrade,
                    ["origin"] = map.Targets.FirstOrDefault( t => t.PackageId.Equals( u.Current.PackageId, StringComparison.OrdinalIgnoreCase ) )?.Origin
                } ).ToArray() )
            } ).ToArray() ),
            ["targets"] = new JsonArray( map.Targets.Select( t => (JsonNode)new JsonObject
            {
                ["packageId"] = t.PackageId,
                ["version"] = t.Version?.ToString(),
                ["state"] = t.State.ToString(),
                ["origin"] = t.Origin,
                ["bound"] = t.Bound?.ToString()
            } ).ToArray() )
        };
    }

    static string CreateCommitMessage( UpgradeMap.RepoUpgrades r )
    {
        var b = new System.Text.StringBuilder();
        b.Append( "chore: aligning " )
         .Append( r.Upgrades.Length )
         .AppendLine( r.Upgrades.Length == 1 ? " external dependency." : " external dependencies." )
         .AppendLine();
        foreach( var u in r.Upgrades )
        {
            b.Append( "- " ).Append( u.Current.PackageId ).Append( ' ' )
             .Append( u.Current.Version ).Append( " -> " ).AppendLine( u.Target.ToString() );
        }
        return b.ToString();
    }

    // A fetch updates the remote tracking references only: no branch moves and no content changes, so the
    // repositories are independent. This is "ckli fetch" applied to the World: same pool, same --max-dop
    // (0 is unbounded), same SoftStop - the first failure aborts this command anyway, since an analysis
    // that doesn't know a remote's state cannot describe what an update would write.
    static async Task<bool> FetchAllAsync( IActivityMonitor monitor,
                                           IReadOnlyList<Repo> repos,
                                           int maxDop,
                                           CancellationToken cancellation )
    {
        using( monitor.OpenInfo( $"Fetching {repos.Count} repositories ({(maxDop <= 0 ? "parallel" : $"--max-dop {maxDop}")})." ) )
        {
            var pool = new ActivityMonitorAsyncPool( maxDop <= 0 ? int.MaxValue : maxDop );
            return await pool.ParallelAsync( repos,
                                             ( monitor, repo, cancellation ) => repo.GitRepository.FetchRemoteBranches( monitor, withTags: false, cancellation: cancellation ),
                                             ParallelErrorBehavior.SoftStop,
                                             cancellation )
                             .ConfigureAwait( false );
        }
    }

    // A branch that is behind its tracked remote is refused, not merged: this command requires a coherent
    // World instead of producing one, so its report and what an apply would write are the same content.
    // Being ahead is fine: there is nothing to merge.
    static bool CheckNoRemoteDivergence( IActivityMonitor monitor, IReadOnlyList<Repo> repos )
    {
        List<string>? behind = null;
        foreach( var repo in repos )
        {
            foreach( var b in repo.GitRepository.Repository.Branches )
            {
                if( b.IsRemote || b.TrackedBranch == null ) continue;
                var d = b.TrackingDetails;
                if( d.BehindBy is > 0 )
                {
                    (behind ??= new List<string>()).Add( $"'{repo.DisplayPath}' branch '{b.FriendlyName}' is {d.BehindBy} commit(s) behind '{b.TrackedBranch.FriendlyName}'" );
                }
            }
        }
        if( behind != null )
        {
            monitor.Error( $"""
                The World is not up to date with its remotes, so an analysis of it would not describe what an update
                would write. Run 'ckli pull' first.
                {behind.Concatenate( Environment.NewLine )}
                """ );
            return false;
        }
        return true;
    }

    static void DisplayUpgrades( IActivityMonitor monitor, CKliEnv context, UpgradeMap map, bool byRepo )
    {
        var screen = context.Screen.ScreenType;
        // A multi line TextBlock trims each of its lines (a raw string literal carries its own indentation),
        // so this report cannot be one text: each line is its own renderable and the indented ones carry
        // their indentation as a left margin.
        var lines = new List<IRenderable>();
        var b = new System.Text.StringBuilder();
        if( map.IsEmpty )
        {
            // The blocked and held sections below still apply: "nothing to update" is most often exactly when
            // a package is being held back, and that is the moment it is worth saying.
            lines.Add( screen.Text( $"""
                Nothing to update on branch '{map.Graph.BranchName}': the {map.Graph.Solutions.Count} repositories of this
                World already reference the {map.Targets.Count( t => t.HasTarget )} resolved external package(s) in their target version.
                """ ) );
        }
        else
        {
            b.Append( "Dependency upgrades of branch '" ).Append( map.Graph.BranchName ).Append( "'" );
            if( byRepo ) b.Append( " by repository" );
            if( map.AnalysisOptions.Narrow ) b.Append( " (--narrow: upstreams only)" );
            b.Append( ':' );
            lines.Add( TakeLine( screen, b ) );
            int packageCount;
            if( byRepo )
            {
                packageCount = RenderByRepository( screen, map, lines, b );
            }
            else
            {
                packageCount = RenderByPackage( screen, map, lines, b );
            }
            b.Append( map.UpgradeCount ).Append( " upgrade(s) " );
            if( !byRepo ) b.Append( "of " ).Append( packageCount ).Append( " package(s) " );
            b.Append( "in " ).Append( map.Upgrades.Length ).Append( " repositories" );
            if( map.DowngradeCount > 0 )
            {
                b.Append( ", including " ).Append( map.DowngradeCount ).Append( " downgrade(s) (▼)" );
            }
            b.Append( '.' );
            lines.Add( TakeLine( screen, b ) );
            // By package, the branch creation is said once at the end: it is a property of the repository, so
            // repeating it under every package that repository appears in would say nothing more.
            if( !byRepo )
            {
                var needBranch = map.Upgrades.Where( r => r.NeedsBranch ).ToList();
                if( needBranch.Count > 0 )
                {
                    // A TextBlock trims its content: the space before the list is a margin, not a trailing
                    // character. The final '.' is carried by the last name so that it cannot be left alone
                    // on a line of its own.
                    IRenderable note = screen.Text( $"The '{map.Graph.BranchName}' branch would be created in:" )
                                             .Box( marginRight: 1 );
                    lines.Add( CreateRepositoryList( screen, note, needBranch.Select( r => r.Repo ), tail: "." ) );
                }
            }
        }
        var blocked = map.Targets.Where( t => t.State is UpgradeMap.TargetState.Conflict ).ToList();
        if( blocked.Count > 0 )
        {
            b.Append( blocked.Count ).Append( " package(s) are blocked by disagreeing World References:" );
            lines.Add( TakeLine( screen, b ) );
            foreach( var t in blocked )
            {
                b.Append( t.PackageId ).Append( ": " ).Append( t.Origin );
                lines.Add( TakeLine( screen, b ).Box( marginLeft: 4 ) );
            }
        }
        // A held package is not a problem to fix: the World configuration says so on purpose. It is reported
        // because the alternative is a silent gap between what the outside publishes and what this World uses.
        var held = map.Targets.Where( t => t.State is UpgradeMap.TargetState.OutOfBound ).ToList();
        if( held.Count > 0 )
        {
            b.Append( held.Count ).Append( " package(s) are held back by the World <Packages> configuration:" );
            lines.Add( TakeLine( screen, b ) );
            foreach( var t in held )
            {
                b.Append( t.PackageId ).Append( ": " ).Append( t.Origin );
                lines.Add( TakeLine( screen, b ).Box( marginLeft: 4 ) );
            }
        }
        context.Screen.Display( screen.Unit.AddBelow( lines ) );

        // The builder's content becomes a single line block and the builder is reset.
        static TextBlock TakeLine( ScreenType screen, System.Text.StringBuilder b )
        {
            var line = screen.Text( b.ToString() );
            b.Clear();
            return line;
        }
    }

    // One row per repository - the build roadmap's row - then its upgrades below it.
    // Returns the number of distinct packages, for the summary line.
    static int RenderByRepository( ScreenType screen, UpgradeMap map, List<IRenderable> lines, System.Text.StringBuilder b )
    {
        var packages = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
        foreach( var r in map.Upgrades )
        {
            // The same row as a build roadmap's: the pivot marker (only when the graph has pivots, exactly
            // as the roadmap decides it) then the repository name, its dirty marker and its link. Every
            // repository listed here is one this command writes to, hence willBeWritten.
            IRenderable row = r.Repo.ToNameRenderable( screen, willBeWritten: true );
            if( map.Graph.HasPivots )
            {
                row = r.Solution.ToPivotPrefixRenderable( screen, marginLeft: 0 ).AddRight( row );
            }
            if( r.NeedsBranch )
            {
                row = row.AddRight( screen.Text( $"[the '{map.Graph.BranchName}' branch would be created]" ).Box( marginLeft: 1 ) );
            }
            lines.Add( row );
            foreach( var u in r.Upgrades )
            {
                packages.Add( u.Current.PackageId );
                b.Append( u.IsDowngrade ? "▼ " : "▲ " )
                 .Append( u.Current.PackageId )
                 .Append( ' ' )
                 .Append( u.Current.Version )
                 .Append( " → " )
                 .Append( u.Target );
                var t = map.Targets.FirstOrDefault( x => x.PackageId.Equals( u.Current.PackageId, StringComparison.OrdinalIgnoreCase ) );
                if( t?.Origin != null ) b.Append( "  (" ).Append( t.Origin ).Append( ')' );
                lines.Add( TakeLine( screen, b ).Box( marginLeft: 4 ) );
            }
        }
        return packages.Count;

        static TextBlock TakeLine( ScreenType screen, System.Text.StringBuilder b )
        {
            var line = screen.Text( b.ToString() );
            b.Clear();
            return line;
        }
    }

    // One row per package - the version it moves to and where that comes from - then one row per version it
    // moves from, with the repositories that are on it.
    // Returns the number of distinct packages, for the summary line.
    static int RenderByPackage( ScreenType screen, UpgradeMap map, List<IRenderable> lines, System.Text.StringBuilder b )
    {
        // A package identifier has exactly one target version: Target.GetUpgrade answers either the resolved
        // Version or the configured bound's Base, and both are package scoped. So this grouping loses nothing,
        // and the origin - which the by repository report repeats on every row - is said once here.
        var byPackage = map.Upgrades.SelectMany( r => r.Upgrades.Select( u => (r.Repo, Upgrade: u) ) )
                                    .GroupBy( x => x.Upgrade.Current.PackageId, StringComparer.OrdinalIgnoreCase )
                                    .OrderBy( g => g.Key, StringComparer.OrdinalIgnoreCase )
                                    .ToList();
        // The version column is as wide as the widest version of the WHOLE report, so the repository lists
        // form one straight column down it instead of one per package.
        int versionLen = map.Upgrades.SelectMany( r => r.Upgrades )
                                     .Max( u => u.Current.Version.ToString().Length );
        foreach( var g in byPackage )
        {
            var target = g.First().Upgrade.Target;
            Throw.DebugAssert( "A package identifier has exactly one target version.",
                               g.All( x => x.Upgrade.Target == target ) );
            b.Append( g.Key ).Append( " → " ).Append( target );
            var t = map.Targets.FirstOrDefault( x => x.PackageId.Equals( g.Key, StringComparison.OrdinalIgnoreCase ) );
            if( t?.Origin != null ) b.Append( "  (" ).Append( t.Origin ).Append( ')' );
            lines.Add( TakeLine( screen, b ) );

            // Greatest version first, so the most behind repositories come last.
            var byVersion = g.GroupBy( x => x.Upgrade.Current.Version )
                             .OrderByDescending( v => v.Key )
                             .ToList();
            // A TextBlock trims its content, so the padding is a right margin and never trailing spaces.
            foreach( var v in byVersion )
            {
                var sVersion = v.Key.ToString();
                b.Append( target < v.Key ? "▼ " : "▲ " ).Append( sVersion );
                IRenderable head = TakeLine( screen, b ).Box( marginRight: 2 + versionLen - sVersion.Length );
                // Inline names: no pivot marker and no dirty gutter here - the grouping is about packages, not
                // about where a repository sits in the graph - but each name keeps its link.
                lines.Add( CreateRepositoryList( screen, head, v.Select( x => x.Repo ) ).Box( marginLeft: 4 ) );
            }
        }
        return byPackage.Count;

        static TextBlock TakeLine( ScreenType screen, System.Text.StringBuilder b )
        {
            var line = screen.Text( b.ToString() );
            b.Clear();
            return line;
        }
    }

    // Builds the head followed by a comma separated list of linked repository names.
    // The list is a FlowContent and NOT a HorizontalContent: a row of N names is a row of N columns that
    // share the screen width, so past ~12 repositories nothing fits and every name is wrapped inside the
    // 10 columns of TextBlock.MinimalWidth. A flow breaks into lines instead, the continuation ones
    // indented under the head.
    static FlowContent CreateRepositoryList( ScreenType screen, IRenderable head, IEnumerable<Repo> repos, string? tail = null )
    {
        var cells = ImmutableArray.CreateBuilder<IRenderable>();
        cells.Add( head );
        // The separator belongs to the name it follows: the two are one cell, so a line break can never
        // land between a name and its comma. (A TextBlock trims its content: the separator's space is a
        // margin, not a trailing character.)
        IRenderable? pending = null;
        foreach( var repo in repos )
        {
            if( pending != null ) cells.Add( pending.AddRight( screen.Text( "," ).Box( marginRight: 1 ) ) );
            pending = repo.ToLinkedNameRenderable( screen, repo.GetNameStyle( willBeWritten: true ) );
        }
        if( pending != null )
        {
            if( tail != null ) pending = pending.AddRight( screen.Text( tail ) );
            cells.Add( pending );
        }
        return screen.Flow( head.Width, cells.DrainToImmutable() );
    }

    // Same resolution as the build commands: the pivots' "dev/" stripped current branch, or --branch.
    BranchName? ResolveBranchName( IActivityMonitor monitor, IReadOnlyList<Repo> pivots, string? branch )
    {
        if( branch == null )
        {
            var ns = _branchModel.BranchNamespace;
            branch = ns.RemoveDevPrefix( pivots[0].GitStatus.CurrentBranchName, out _ );
            for( int i = 1; i < pivots.Count; ++i )
            {
                var other = ns.RemoveDevPrefix( pivots[i].GitStatus.CurrentBranchName, out _ );
                if( other != branch )
                {
                    monitor.Error( $"""
                        Multiple Repo are selected and current checked out branches differ, the --branch <name> must be specified.
                        (At least, '{pivots[0].DisplayPath}' is on '{branch}' and '{pivots[i].DisplayPath}' is on '{other}'.)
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
        return _branchModel.BranchNamespace.FindRequired( monitor, branch );
    }
}
