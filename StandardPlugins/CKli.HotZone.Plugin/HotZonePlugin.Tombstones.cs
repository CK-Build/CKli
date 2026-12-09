using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Core;
using CKli.ShallowSolution.Plugin;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CKli.HotZone.Plugin;

public sealed partial class HotZonePlugin
{
    /// <summary>
    /// A tombstone project (see "ckli project retire") whose package is published in a stable version: its last
    /// version exists, the project must be removed from the root branch.
    /// </summary>
    /// <param name="ProjectPath">The path of the ".csproj" file, relative to the repository root.</param>
    /// <param name="PackageId">The retired package.</param>
    /// <param name="Version">Its greatest published stable version, built from the tombstone.</param>
    public sealed record PublishedTombstone( NormalizedPath ProjectPath, string PackageId, SVersion Version );

    /// <summary>
    /// Gets the tombstone projects of a commit whose package is published in a stable version. On the root branch,
    /// they must be removed: they are published once, and a build of the root branch is blocked until they are
    /// removed ("ckli issue --fix").
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository.</param>
    /// <param name="commit">The commit to analyze.</param>
    /// <returns>The published tombstones (often empty) or null on error.</returns>
    public IReadOnlyList<PublishedTombstone>? GetPublishedTombstones( IActivityMonitor monitor, Repo repo, Commit commit )
    {
        var content = _shallowSolution.GetRequiredContent( monitor, repo, commit, useWorkingFolder: false );
        if( content == null ) return null;
        return FindPublishedTombstones( monitor, repo, content.Projects, _shallowSolution.GetFiles( commit, useWorkingFolder: false ) );
    }

    List<PublishedTombstone> FindPublishedTombstones( IActivityMonitor monitor,
                                                      Repo repo,
                                                      IEnumerable<GitSolutionContent.Project> projects,
                                                      INormalizedFileProvider files )
    {
        var result = new List<PublishedTombstone>();
        // The published stable versions ("local/" and "building/" versions are not published), greatest first.
        var stables = _versionTag.Get( monitor, repo ).AllVersions
                                 .Where( x => !x.Version.IsPrerelease
                                              && !x.Version.HasFakeMetadata
                                              && !x.Version.IsBuildingOrLocal()
                                              && x.Commit.BuildContentInfo != null )
                                 .OrderByDescending( x => x.Version )
                                 .ToList();
        if( stables.Count == 0 ) return result;
        foreach( var p in projects )
        {
            if( !IsTombstoneFile( monitor, repo, files, p.Path, p.Name ) ) continue;
            // The stable versions that produced the package before its retirement are not its tombstone: it is
            // published when the greatest stable version that produced the package was built from it.
            var (v, _, c) = stables.FirstOrDefault( x => x.Commit.BuildContentInfo!.Produced.Contains( p.Name, StringComparer.OrdinalIgnoreCase ) );
            if( v != null
                && IsTombstoneFile( monitor, repo, _shallowSolution.GetFiles( c.Commit, useWorkingFolder: false ), p.Path, p.Name ) )
            {
                result.Add( new PublishedTombstone( p.Path, p.Name, v ) );
            }
        }
        return result;
    }

    static bool IsTombstoneFile( IActivityMonitor monitor, Repo repo, INormalizedFileProvider files, NormalizedPath path, string packageId )
    {
        var f = files.GetFileInfo( path );
        if( f == null ) return false;
        try
        {
            using var s = f.CreateReadStream();
            return IsTombstone( XDocument.Load( s ), packageId );
        }
        catch( Exception ex )
        {
            monitor.Warn( $"Unable to read '{repo.DisplayPath}/{path}'.", ex );
            return false;
        }
    }

    // On the root branch, a tombstone whose stable version is published is removed: its folder is deleted and it
    // is removed from the solution.
    void OnContentIssue( ContentIssueEventArgs e )
    {
        if( !e.Branch.BranchName.IsRoot ) return;
        // A missing solution is not our business: TryGetSolution would report it as a manual issue.
        var slnxPath = new NormalizedPath( $"{e.Repo.DisplayPath.LastPart}.slnx" );
        var slnx = e.Content.GetFileInfo( slnxPath );
        if( slnx == null
            || !e.TryGetSolution( e.Monitor, out var solution )
            || solution == null )
        {
            return;
        }
        var tombstones = FindPublishedTombstones( e.Monitor, e.Repo, solution.Projects, e.Content );
        if( tombstones.Count == 0 ) return;
        foreach( var t in tombstones )
        {
            e.Monitor.Info( ScreenType.ScreenTag,
                            $"Tombstone '{t.PackageId}' of '{e.Repo.DisplayPath}' is published (v{t.Version}): it must be removed from '{e.Branch.BranchName.Name}'." );
            e.Issues.DeleteFolder( t.ProjectPath.RemoveLastPart() );
        }
        string text;
        using( var r = new StreamReader( slnx.CreateReadStream() ) )
        {
            text = r.ReadToEnd();
        }
        e.Issues.UpdateFile( slnxPath, () => RemoveProjects( text, tombstones.Select( t => t.ProjectPath ) ) );
    }

    // Removes projects from a ".slnx" content (and the solution folders left empty).
    static string RemoveProjects( string slnx, IEnumerable<NormalizedPath> projectPaths )
    {
        var doc = XDocument.Parse( slnx );
        var paths = projectPaths.Select( p => p.Path ).ToHashSet( StringComparer.OrdinalIgnoreCase );
        foreach( var p in doc.Root!.Descendants( "Project" )
                                   .Where( p => paths.Contains( new NormalizedPath( (string?)p.Attribute( "Path" ) ).Path ) )
                                   .ToList() )
        {
            p.Remove();
        }
        foreach( var f in doc.Root.Descendants( "Folder" ).Where( f => !f.HasElements ).ToList() )
        {
            f.Remove();
        }
        // The solution keeps its newline (the one of its first line).
        int firstNewLine = slnx.IndexOf( '\n' );
        var newLine = firstNewLine < 0 ? Environment.NewLine : firstNewLine > 0 && slnx[firstNewLine - 1] == '\r' ? "\r\n" : "\n";
        var b = new StringBuilder();
        using( var w = XmlWriter.Create( b, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true, NewLineChars = newLine } ) )
        {
            doc.Root.Save( w );
        }
        return b.Append( newLine ).ToString();
    }
}
