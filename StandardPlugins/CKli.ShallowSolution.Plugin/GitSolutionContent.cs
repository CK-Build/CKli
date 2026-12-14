using CK.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Xml.Linq;

namespace CKli.ShallowSolution.Plugin;

/// <summary>
/// Read only model of a solution as a consumer/producer of packages.
/// <para>
/// This only exposes the <see cref="Projects"/> and the <see cref="Consumed"/> packages.
/// </para>
/// </summary>
public partial class GitSolutionContent
{
    readonly HashSet<PackageInstance> _consumed;
    readonly HashSet<PackageInstance> _scriptConsumed;
    readonly List<Project> _projects;
    // The version first met for each package identifier and the file that carries it: this is what
    // rejects a solution referencing one identifier in two versions. Only used while loading.
    readonly Dictionary<string, (SVersion Version, NormalizedPath Path)> _firstMet;
    // The references read from the files, in load order, and the <PackageReference Remove="..." /> of the
    // regular projects (the Roslyn components are not here). Only used while loading: a reference of a
    // "Directory.Build.props" can only be resolved once every project that inherits it is known.
    readonly List<LoadedReference> _loadedReferences;
    readonly List<ProjectRemoves> _projectRemoves;

    // A <PackageReference Include="..."/> or a <PackageVersion Include="..."/>. InheritedFrom is the folder of its
    // "Directory.Build.props", null when it is from a project file or a "Directory.Packages.props".
    sealed record LoadedReference( NormalizedPath Path, string PackageId, SVersion? Version, SVersion? VersionOverride, NormalizedPath? InheritedFrom );

    // The packages removed by a regular project from what it inherits ("Removed") and, among them, the ones that
    // removed none of its own previous references (they are expected to come from a "Directory.Build.props").
    sealed class ProjectRemoves( Project project )
    {
        public Project Project { get; } = project;
        public HashSet<string> Removed { get; } = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
        public List<string> NotOwn { get; } = new List<string>();
    }

    /// <summary>
    /// Gets the projects.
    /// </summary>
    public IReadOnlyList<Project> Projects => _projects;

    /// <summary>
    /// Gets all the &lt;PackageReference ... /&gt; that have been found in <see cref="Projects"/> files
    /// and all "Directory.Build.props" (reachable from Projects), plus the "//ck-package Name@Version" directives of
    /// the "Deployment/GenerateAssets.cs" script (see <see cref="GenerateAssetsScript"/>): the packages that the
    /// deployment adds to an App are first class references.
    /// <para>
    /// A project that is a <see cref="Project.IsRoslynComponent"/> has no dependency: neither its own references nor the
    /// ones it inherits from the "Directory.Build.props" are considered. A &lt;PackageReference Remove="..." /&gt;
    /// of a project removes the package from what the project inherits: a reference of a "Directory.Build.props" is
    /// consumed only if at least one regular project inherits it and doesn't remove it.
    /// </para>
    /// </summary>
    public IReadOnlySet<PackageInstance> Consumed => _consumed;

    /// <summary>
    /// Gets the "second class" package references: the "#:package Name@Version" directives of the
    /// "Deployment/GenerateAssets.cs" script (see <see cref="GenerateAssetsScript"/>).
    /// <para>
    /// They order the builds (the script runs with the packages of its World) and they are upgraded
    /// like the <see cref="Consumed"/> ones when the solution is built, but they never trigger a build on their
    /// own: they are not considered by the <c>HasUpdates</c> methods. The one version per package identifier
    /// rule covers both sets. The "//ck-package" directives of the same script are not here: they are <see cref="Consumed"/>.
    /// </para>
    /// </summary>
    public IReadOnlySet<PackageInstance> ScriptConsumed => _scriptConsumed;

    /// <summary>
    /// Gets whether the solution has at least one dependency that must be updated considering the <paramref name="mapping"/>. 
    /// </summary>
    /// <param name="mapping">The package mapping to consider.</param>
    /// <returns>True if the dependencies should be updated, false otherwise.</returns>
    public bool HasUpdates( IPackageMapping mapping ) => _consumed.Any( p => mapping.TryGetMappedVersion( p.PackageId, p.Version, out var version ) && p.Version != version );

    /// <summary>
    /// Gets whether at least one of the <see cref="ScriptConsumed"/> must be updated considering the <paramref name="mapping"/>.
    /// This never triggers a build: when the solution is built for another reason, this tells that its
    /// "GenerateAssets.cs" will be updated (a commit is added).
    /// </summary>
    /// <param name="mapping">The package mapping to consider.</param>
    /// <returns>True if the script will be updated, false otherwise.</returns>
    public bool HasScriptUpdates( IPackageMapping mapping ) => _scriptConsumed.Any( p => mapping.TryGetMappedVersion( p.PackageId, p.Version, out var version ) && p.Version != version );

    /// <summary>
    /// Gets whether the solution has at least one dependency that must be updated considering the <paramref name="mapping"/> and collects these updates.
    /// </summary>
    /// <param name="mapping">The package mapping to consider.</param>
    /// <param name="updates">On success, the non null updates that must be done.</param>
    /// <returns>True if the dependencies should be updated, false otherwise.</returns>
    public bool HasUpdates( IPackageMapping mapping, [NotNullWhen( true )] ref PackageMapper? updates )
    {
        bool hasUpdates = false;
        foreach( var p in _consumed )
        {
            if( mapping.TryGetMappedVersion( p.PackageId, p.Version, out var version ) && p.Version != version )
            {
                updates ??= new PackageMapper();
                updates.Add( p.PackageId, p.Version, version );
                hasUpdates = true;
            }
        }
        return hasUpdates;
    }

    /// <summary>
    /// Gets whether the solution has at least one dependency that must be updated considering any number of <paramref name="mappings"/>
    /// and collects these updates.
    /// </summary>
    /// <param name="updates">Called for each update that must be made. The last parameter is the index of the mapping in <paramref name="mappings"/>.</param>
    /// <param name="mappings">The package mappings to consider in priority order. Some may be null: they are ignored but their index matters.</param>
    /// <returns>True if the dependencies should be updated, false otherwise.</returns>
    public bool HasUpdates( Action<PackageInstance, SVersion, int> updates, params ReadOnlySpan<IPackageMapping?> mappings )
    {
        bool hasUpdates = false;
        foreach( var p in _consumed )
        {
            for( int i = 0; i < mappings.Length; ++i )
            {
                var m = mappings[i];
                if( m != null && m.TryGetMappedVersion( p.PackageId, p.Version, out var version ) && p.Version != version )
                {
                    hasUpdates = true;
                    updates( p, version, i );
                    break;
                }
            }
        }
        return hasUpdates;
    }

    private protected GitSolutionContent()
    {
        _consumed = new HashSet<PackageInstance>();
        _scriptConsumed = new HashSet<PackageInstance>();
        _projects = new List<Project>();
        _firstMet = new Dictionary<string, (SVersion, NormalizedPath)>( StringComparer.OrdinalIgnoreCase );
        _loadedReferences = new List<LoadedReference>();
        _projectRemoves = new List<ProjectRemoves>();
    }

    internal static GitSolutionContent? Create( IActivityMonitor monitor, INormalizedFileProvider files, XDocument doc )
    {
        var s = new GitSolutionContent();
        return s.Initialize( monitor, files, doc ) ? s : null;
    }

    internal bool Initialize( IActivityMonitor monitor, INormalizedFileProvider files, XDocument doc )
    {
        return CommonSolution.LoadAllProjectFiles( monitor,
                                                   files,
                                                   doc.Root!,
                                                   LoadOptions.None,
                                                   AddProjectFile )
               && ResolveReferences( monitor )
               && ReadScriptPackages( monitor, files );
    }

    // After the project files: a version conflict names the project file first.
    bool ReadScriptPackages( IActivityMonitor monitor, INormalizedFileProvider files )
    {
        var f = files.GetFileInfo( GenerateAssetsScript.FilePath );
        if( f == null ) return true;
        string text;
        try
        {
            using var r = new System.IO.StreamReader( f.CreateReadStream() );
            text = r.ReadToEnd();
        }
        catch( Exception ex )
        {
            monitor.Error( $"Unable to read file '{GenerateAssetsScript.FilePath}'.", ex );
            return false;
        }
        return GenerateAssetsScript.ReadPackages( monitor, text, ( packageId, version, isFirstClass ) =>
        {
            // The script can only use a version of a package of this solution that exists before the build (the
            // built one reaches the local feed after the script ran): such a "#:package" is ignored, it is never
            // upgraded. A "//ck-package" of this solution is an error: the solution can reference its own project.
            if( _projects.Any( p => p.Name.Equals( packageId, StringComparison.OrdinalIgnoreCase ) ) )
            {
                if( !isFirstClass ) return true;
                monitor.Error( $"""
                                Invalid '//ck-package {packageId}@{version}' in '{GenerateAssetsScript.FilePath}': '{packageId}' is a project of this solution.
                                The deployment can't use a version that is built after the script needs it: reference the project instead.
                                """ );
                return false;
            }
            // A "//ck-package" is a first class reference: it is Consumed (only its rewrite is the script's).
            return AddConsumed( monitor, GenerateAssetsScript.FilePath, packageId, version, isFirstClass ? _consumed : _scriptConsumed );
        } );
    }

    // Only collects the references: ResolveReferences consumes them once every file is loaded.
    bool AddProjectFile( IActivityMonitor monitor, NormalizedPath path, XElement project )
    {
        if( path.LastPart.EndsWith( ".csproj", StringComparison.OrdinalIgnoreCase ) )
        {
            var p = new Project( path, project );
            _projects.Add( p );
            // A Roslyn component has no dependency at all: its references are not even read.
            if( p.IsRoslynComponent ) return true;
            var removes = new ProjectRemoves( p );
            _projectRemoves.Add( removes );
            return HandlePackageReferences( monitor, path, project, removes );
        }
        if( path.LastPart.Equals( "Directory.Build.props", StringComparison.OrdinalIgnoreCase ) )
        {
            return HandlePackageReferences( monitor, path, project, null );
        }
        Throw.DebugAssert( path.LastPart.Equals( "Directory.Packages.props", StringComparison.OrdinalIgnoreCase ) );
        foreach( var e in project.Descendants( XNames.PackageVersion ) )
        {
            var packageId = CommonSolution.GetIncludedName( monitor, path, e, CK.Core.LogLevel.Error );
            if( packageId == null
                || !CommonSolution.ReadVersionAttribute( monitor, path, e, XNames.Version, "Version", out var _, out var version ) )
            {
                return false;
            }
            Throw.DebugAssert( version != null );
            _loadedReferences.Add( new LoadedReference( path, packageId, version, null, null ) );
        }
        return true;

        // removes is null for a "Directory.Build.props".
        bool HandlePackageReferences( IActivityMonitor monitor, NormalizedPath path, XElement project, ProjectRemoves? removes )
        {
            foreach( var e in project.Descendants( XNames.PackageReference ) )
            {
                if( !CommonSolution.CheckUpdateItem( monitor, path, e, out var isUpdate ) )
                {
                    return false;
                }
                // An Update item without version only changes metadata.
                if( isUpdate ) continue;
                if( CommonSolution.IsRemoveItem( e, out var removed ) )
                {
                    if( removes == null )
                    {
                        monitor.Warn( $"""
                                       Ignored '{e}' in '{path}'.
                                       A <PackageReference Remove="..." /> is only handled in a project file.
                                       """ );
                        continue;
                    }
                    // Like MSBuild (Conditions aside), a Remove applies to what has been defined before it: the
                    // previous references of the project itself and all the inherited ones.
                    foreach( var removedId in removed )
                    {
                        removes.Removed.Add( removedId );
                        if( _loadedReferences.RemoveAll( r => r.Path == path && r.PackageId.Equals( removedId, StringComparison.OrdinalIgnoreCase ) ) == 0 )
                        {
                            removes.NotOwn.Add( removedId );
                        }
                    }
                    continue;
                }
                var packageId = CommonSolution.GetIncludedName( monitor, path, e, CK.Core.LogLevel.Error );
                if( packageId == null )
                {
                    return false;
                }
                if( !CommonSolution.ReadVersionAttribute( monitor, path, e, XNames.VersionOverride, null, out var _, out var versionOverride ) )
                {
                    return false;
                }
                SVersion? version = null;
                if( versionOverride == null
                    && !CommonSolution.ReadVersionAttribute( monitor, path, e, XNames.Version, null, out var _, out version ) )
                {
                    return false;
                }
                // A reference with neither attribute is kept: it contributes nothing (its version is centrally
                // managed and the <PackageVersion> declaration carries it) but a Remove can target it.
                // The cast is required: a bare null would be implicitly converted to an empty NormalizedPath.
                _loadedReferences.Add( new LoadedReference( path, packageId, version, versionOverride, removes == null ? path.RemoveLastPart() : (NormalizedPath?)null ) );
            }
            return true;
        }
    }

    // Consumes the loaded references, in load order (the "first met" of a version conflict is the same as if they
    // were consumed while loading).
    bool ResolveReferences( IActivityMonitor monitor )
    {
        foreach( var p in _projectRemoves )
        {
            foreach( var packageId in p.NotOwn )
            {
                if( !_loadedReferences.Any( r => r.InheritedFrom is NormalizedPath folder
                                                 && r.PackageId.Equals( packageId, StringComparison.OrdinalIgnoreCase )
                                                 && Inherits( p.Project, folder ) ) )
                {
                    monitor.Warn( $"""
                                   '<PackageReference Remove="{packageId}" />' in '{p.Project.Path}' removes nothing: no reference to '{packageId}' is defined before it
                                   in the project or in a "Directory.Build.props" of its folders.
                                   """ );
                }
            }
        }
        foreach( var r in _loadedReferences )
        {
            // A reference of a "Directory.Build.props" is consumed only if a regular project inherits it and
            // doesn't remove it.
            if( r.InheritedFrom is NormalizedPath folder
                && !_projectRemoves.Any( p => Inherits( p.Project, folder ) && !p.Removed.Contains( r.PackageId ) ) )
            {
                continue;
            }
            if( r.VersionOverride != null )
            {
                // A VersionOverride is exempt from the one version per identifier rule: under central
                // package management it exists precisely to differ from the declared <PackageVersion>,
                // and it is the only way to say so (a <PackageReference Version="..."/> alongside a
                // <PackageVersion> is the NuGet error NU1008). It is not recorded as the first met one
                // either: a later regular reference must be compared to the declaration, not to this.
                _consumed.Add( new PackageInstance( r.PackageId, r.VersionOverride ) );
            }
            else if( r.Version != null && !AddConsumed( monitor, r.Path, r.PackageId, r.Version ) )
            {
                return false;
            }
        }
        _loadedReferences.Clear();
        _projectRemoves.Clear();
        return true;

        // The "Directory.Build.props" of the folders from the project's one up to the root (the empty path,
        // included), exactly like CommonSolution.LoadAllProjectFiles loads them.
        static bool Inherits( Project p, NormalizedPath folder )
        {
            for( var f = p.Path.RemoveLastPart(); ; f = f.RemoveLastPart() )
            {
                if( f.Equals( folder ) ) return true;
                if( f.IsEmptyPath ) return false;
            }
        }
    }

    // Collects a package instance and enforces the one version per package identifier rule.
    //
    // A repository may reference a package identifier in ONE version only. This is deliberately decided
    // on the shallow read, which ignores every Condition: two conditional <PackageReference> across
    // target frameworks are two versions and are refused like any other pair. A single version per
    // identifier is what the whole dependency model is made of - the mapping that aligns and rewrites
    // references is a package identifier to version map and structurally cannot express two, and a
    // produced package carries one version for each of its dependencies.
    //
    // Discrepancies BETWEEN repositories are a different matter entirely: they are expected, transient
    // and healed by the build (the greatest referenced version wins). Only this repository local case is
    // an error, and it is one precisely because nothing can heal it: aligning it would silently rewrite
    // one of the two references and change what the developer wrote.
    bool AddConsumed( IActivityMonitor monitor, NormalizedPath path, string packageId, SVersion version, HashSet<PackageInstance>? target = null )
    {
        if( _firstMet.TryGetValue( packageId, out var already ) )
        {
            if( already.Version != version )
            {
                monitor.Error( $"""
                                Package '{packageId}' is referenced in two versions by this repository:
                                '{already.Version}' in '{already.Path}'
                                '{version}' in '{path}'
                                A repository must reference one version per package identifier,
                                conditional references across target frameworks included: the dependency
                                alignment maps a package identifier to a single version and cannot
                                express two.
                                """ );
                return false;
            }
        }
        else
        {
            _firstMet.Add( packageId, (version, path) );
        }
        (target ?? _consumed).Add( new PackageInstance( packageId, version ) );
        return true;
    }
}

