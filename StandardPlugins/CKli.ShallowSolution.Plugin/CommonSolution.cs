using CK.Core;
using Microsoft.Extensions.FileProviders;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace CKli.ShallowSolution.Plugin;

/// <summary>
/// Defines share helpers that are used by the different "solution" flavors. 
/// </summary>
static class CommonSolution
{
    /// <summary>
    /// Loads all projects defined in a .slnx file (&lt;Project Path="..." .../&gt;) as well
    /// as all "Directory.Packages.props" and "Directory.Build.props" (case insensitive) from
    /// each project folder up to the root, the root included.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="root">The root that contains the <paramref name="solution"/>.</param>
    /// <param name="solution">The &lt;Solution&gt; element.</param>
    /// <param name="loadOptions"><see cref="LoadOptions"/> for project documents.</param>
    /// <param name="collector">Project collector.</param>
    /// <returns>True on success, false on error.</returns>
    internal static bool LoadAllProjectFiles( IActivityMonitor monitor,
                                              INormalizedFileProvider root,
                                              XElement solution,
                                              LoadOptions loadOptions,
                                              Func<IActivityMonitor, NormalizedPath, XElement,bool> collector )
    {
        var dedupFolders = new HashSet<string>();
        foreach( var xmlProject in solution.Descendants( XNames.Project ) )
        {
            NormalizedPath path = (string?)xmlProject.Attribute( XNames.Path );
            if( !path.IsEmptyPath )
            {
                var fInfo = root.GetFileInfo( path );
                if( fInfo == null )
                {
                    monitor.Warn( $"Missing file '{path}' declared by '{xmlProject}'." );
                }
                else
                {
                    if( !LoadProjectFile( monitor, root, collector, fInfo, path, loadOptions )
                        || !LoadDirectoryFiles( monitor, root, collector, path.RemoveLastPart(), dedupFolders, loadOptions ) )
                    {
                        return false;
                    }
                }
            }
        }
        return true;

        static bool LoadProjectFile( IActivityMonitor monitor,
                                     INormalizedFileProvider files,
                                     Func<IActivityMonitor, NormalizedPath, XElement,bool> collector,
                                     IFileInfo fInfo,
                                     NormalizedPath path,
                                     LoadOptions loadOptions )
        {
            try
            {
                using var stream = fInfo.CreateReadStream();
                var d = XDocument.Load( stream, loadOptions );
                return collector( monitor, path, d.Root! );
            }
            catch( Exception ex )
            {
                monitor.Error( $"Unable to load file '{path}'.", ex );
                return false;
            }
        }

        static bool LoadDirectoryFiles( IActivityMonitor monitor,
                                        INormalizedFileProvider files,
                                        Func<IActivityMonitor, NormalizedPath, XElement,bool> collector,
                                        NormalizedPath path,
                                        HashSet<string> dedupFolders,
                                        LoadOptions loadOptions )
        {
            // The root folder is the empty path: it is loaded too, and it ends the walk.
            if( !dedupFolders.Add( path ) )
            {
                return true;
            }
            if( !LoadOptional( monitor, files, collector, path, loadOptions, "Directory.Packages.props" ) )
            {
                return false;
            }
            if( !LoadOptional( monitor, files, collector, path, loadOptions, "Directory.Build.props" ) )
            {
                return false;
            }
            return path.IsEmptyPath
                   || LoadDirectoryFiles( monitor, files, collector, path.RemoveLastPart(), dedupFolders, loadOptions );

            static bool LoadOptional( IActivityMonitor monitor,
                                      INormalizedFileProvider files,
                                      Func<IActivityMonitor, NormalizedPath, XElement,bool> collector,
                                      NormalizedPath path,
                                      LoadOptions loadOptions,
                                      string fName )
            {
                var packageProps = path.AppendPart( fName );
                var fPackageProps = files.GetFileInfo( packageProps );
                if( fPackageProps != null
                    && !LoadProjectFile( monitor, files, collector, fPackageProps, packageProps, loadOptions ) )
                {
                    return false;
                }
                return true;
            }
        }

    }


    /// <summary>
    /// Gets whether a project is a compiler (Roslyn) extension: it has a &lt;IsRoslynComponent&gt;true&lt;/IsRoslynComponent&gt;
    /// property (case insensitive, like MSBuild). The package references of such a project are totally ignored: an
    /// analyzer or a source generator targets the compiler that runs it, it pins the version of the compiler packages
    /// it is built against, and these versions must never be aligned with (or upgraded like) the rest of the World.
    /// </summary>
    /// <param name="projectRoot">The &lt;Project&gt; element of a ".csproj" file.</param>
    /// <returns>True if this project is a Roslyn component.</returns>
    internal static bool IsRoslynComponent( XElement projectRoot )
    {
        return projectRoot.Elements( XNames.PropertyGroup )
                          .SelectMany( g => g.Elements( XNames.IsRoslynComponent ) )
                          .Any( e => e.Value.Trim().Equals( "true", StringComparison.OrdinalIgnoreCase ) );
    }

    /// <summary>
    /// Gets whether an item is a "Remove" item (like &lt;PackageReference Remove="..." /&gt;): it has no Include
    /// but a Remove attribute.
    /// </summary>
    /// <param name="e">The item element.</param>
    /// <param name="removed">The non empty, semicolon separated, removed names.</param>
    /// <returns>True if this is a Remove item.</returns>
    internal static bool IsRemoveItem( XElement e, out string[] removed )
    {
        var a = e.Attribute( XNames.Remove );
        if( a == null || e.Attribute( XNames.Include ) != null )
        {
            removed = [];
            return false;
        }
        removed = a.Value.Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
        return true;
    }

    /// <summary>
    /// Handles an "Update" item (like &lt;PackageReference Update="..." /&gt;): it has no Include but an Update attribute.
    /// <para>
    /// An Update item changes the metadata of the items defined before it. One that changes no version (only metadata
    /// like PrivateAssets) is skipped. One that changes the version of an inherited reference is an error: it would give
    /// a package another version in one project only, and the version that the build must update would be in an item
    /// that only exists by reference to another one.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="sourceFilePath">The path to log on error.</param>
    /// <param name="e">The item element.</param>
    /// <param name="isUpdate">True if this is an Update item.</param>
    /// <returns>True on success (not an Update item or one without version), false on error.</returns>
    internal static bool CheckUpdateItem( IActivityMonitor monitor, string sourceFilePath, XElement e, out bool isUpdate )
    {
        isUpdate = e.Attribute( XNames.Update ) != null && e.Attribute( XNames.Include ) == null;
        if( isUpdate
            && (e.Attribute( XNames.Version ) != null || e.Attribute( XNames.VersionOverride ) != null
                || e.Element( XNames.Version ) != null || e.Element( XNames.VersionOverride ) != null) )
        {
            monitor.Error( $"""
                            Unsupported version in:
                            {e}
                            In file '{sourceFilePath}'.
                            A <PackageReference Update="..." /> can only change metadata (like PrivateAssets), not the version: set the version
                            where the package reference is included.
                            """ );
            return false;
        }
        return true;
    }

    /// <summary>
    /// Reads a required Include="..." attribute of any XElement.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="sourceFilePath">The path to log on error.</param>
    /// <param name="e">The element to read from.</param>
    /// <param name="logLevel">Log level to use to emit the "Missing Include ..." message.</param>
    /// <returns>The included name or null is not found.</returns>
    internal static string? GetIncludedName( IActivityMonitor monitor, string sourceFilePath, XElement e, LogLevel logLevel )
    {
        var name = e.Attribute( XNames.Include )?.Value;
        if( string.IsNullOrEmpty( name ) )
        {
            monitor.Log( logLevel, $"""
                                    Missing Include attribute in:
                                    {e}
                                    in '{sourceFilePath}'.
                                    """ );
            return null;
        }
        return name;
    }

    /// <summary>
    /// Centralized handling of a Version="..." attribute.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="sourceFilePath">The path to log on error.</param>
    /// <param name="e">The element to read from.</param>
    /// <param name="attributeName">The attribute name.</param>
    /// <param name="attributeRequiredMessage">The "Expected ..." message part if the attribute is required.</param>
    /// <param name="a">Outputs the attribute if found.</param>
    /// <param name="version">Outputs the version if the attribute has been found and the version is successfully parsed.</param>
    /// <returns>True on success, false on error.</returns>
    internal static bool ReadVersionAttribute( IActivityMonitor monitor,
                                              string sourceFilePath,
                                              XElement e,
                                              XName attributeName,
                                              string? attributeRequiredMessage,
                                              out XAttribute? a,
                                              out SVersion? version )
    {
        a = e.Attribute( attributeName );
        if( a == null )
        {
            version = null;
            if( attributeRequiredMessage != null )
            {
                monitor.Error( $"""
                                Expected {attributeRequiredMessage} in:
                                {e}
                                In file '{sourceFilePath}'.
                                """ );
                return false;
            }
            return true;
        }
        if( !SVersion.TryParse( a.Value, out version ) )
        {
            monitor.Error( $"""
                            Unable to parse {attributeName.LocalName} in:
                            {e}
                            Error: {version.ErrorMessage}
                            In file '{sourceFilePath}'.
                            """ );
            return false;
        }
        return true;
    }

}



