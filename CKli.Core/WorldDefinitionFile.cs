using CK.Core;
using CK.Packaging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace CKli.Core;

/// <summary>
/// Helper around a World.xml definition file.
/// </summary>
public sealed class WorldDefinitionFile
{
    /// <summary>
    /// Describes <see cref="WorldName.IsValidLTSName(ReadOnlySpan{char})"/> for the user.
    /// </summary>
    internal const string InvalidLTSNameMessage = "Must be at least 3 characters that starts with '@', "
                                                  + "only ASCII lowercase characters, digits, - (hyphen), _ (underscore) and '.' (dot).";

    static Func<IActivityMonitor,string,string>? _repositoryUrlHook;
    readonly XElement _root;
    readonly XElement _plugins;
    readonly List<WorldReference> _references;
    readonly LocalWorldName _world;
    List<World.RepoLayout>? _layout;
    Dictionary<XName, (XElement Config, bool IsDisabled)>? _pluginsConfiguration;
    PluginCompileMode? _compileMode;
    SVersion? _pinnedCKliVersion;
    bool _pinnedCKliVersionRead;
    bool _allowEdit;
    bool _isDirty;

    /// <summary>
    /// Drives the <see cref="Repo.Index"/>.
    /// </summary>
    public enum LayoutRepoOrder
    {
        /// <summary>
        /// Follows the order in the definition file.
        /// This is the default.
        /// </summary>
        DefinitionFile,

        /// <summary>
        /// Orders by the repository path (consider the layout folders).
        /// </summary>
        Path,

        /// <summary>
        /// Orders by repository name.
        /// </summary>
        Name
    }

    /// <summary>
    /// Gets or sets the <see cref="LayoutRepoOrder"/>.
    /// </summary>
    public static LayoutRepoOrder RepoOrder { get; set; }

    WorldDefinitionFile( LocalWorldName world, XElement root, XElement plugins, List<WorldReference> references )
    {
        Throw.DebugAssert( root.Document != null );
        _root = root;
        _plugins = plugins;
        _references = references;
        _root.Document.Changed += OnDocumentChanged;
        _world = world;
    }

    void OnDocumentChanged( object? sender, XObjectChangeEventArgs e )
    {
        if( _allowEdit )
        {
            _isDirty = true;
        }
        else
        {
            Throw.InvalidOperationException( "Xml Definition file must not be changed." );
        }
    }

    /// <summary>
    /// Gets the world defined by this file.
    /// </summary>
    public LocalWorldName World => _world;

    /// <summary>
    /// Gets the root element.
    /// Must not be mutated otherwise a <see cref="InvalidOperationException"/> is raised.
    /// <para>
    /// This root carries the optional "MinCKliVersion" and "CKliVersion" attributes (see
    /// <see cref="PinnedCKliVersion"/>). There is no API to change the "MinCKliVersion": it must be done by
    /// code or manually.
    /// </para>
    /// </summary>
    public XElement XmlRoot => _root;

    /// <summary>
    /// Gets the CKli version this world is pinned to or null when it is not pinned.
    /// <para>
    /// This is the "CKliVersion" attribute of the <see cref="XmlRoot"/>. Its syntax and its equality with
    /// <see cref="World.CKliVersion"/> have been validated by <see cref="LocalWorldName.LoadDefinitionFile(IActivityMonitor)"/>:
    /// reaching here, a non null version is necessarily the running CKli's one (except when CKli is locally
    /// compiled - version "0.0.0-0" - where the pin is ignored with a warning).
    /// </para>
    /// <para>
    /// A pinned world builds its plugins against that version instead of the running CKli's one: this is what
    /// keeps a LTS world frozen. When null, each developer uses its own CKli version and nothing in the Stack
    /// repository records it. "ckli world lts create" pins the world it creates.
    /// </para>
    /// <para>
    /// Like "MinCKliVersion", there is no API to change it: it must be done by code or manually.
    /// </para>
    /// </summary>
    public SVersion? PinnedCKliVersion
    {
        get
        {
            if( !_pinnedCKliVersionRead )
            {
                _pinnedCKliVersionRead = true;
                var a = _root.Attribute( XNames.CKliVersion )?.Value;
                if( !string.IsNullOrWhiteSpace( a ) ) _pinnedCKliVersion = SVersion.Parse( a );
            }
            return _pinnedCKliVersion;
        }
    }

    /// <summary>
    /// Gets the optional LockPrefix attribute of the root element: the prefix of the Git references that lock
    /// this world's Stack. Null when the attribute is absent (<see cref="StackRepository.DefaultLockPrefix"/>
    /// is then used).
    /// <para>
    /// This is a <b>Stack</b> level setting that only the default World's definition file can carry: every
    /// World of a Stack locks in the one Stack repository, so whether a reference name is accepted there is
    /// the same answer for all of them. A copy on a LTS World could only diverge from the one that is used,
    /// so <see cref="Create"/> refuses it and "ckli world lts create" does not propagate it.
    /// </para>
    /// <para>
    /// Use <see cref="StackRepository.GetLockPrefix(IActivityMonitor, out string)"/> to obtain the effective
    /// prefix: it resolves the default World's value and the default whatever the current World is.
    /// </para>
    /// </summary>
    public string? LockPrefix => _root.Attribute( XNames.LockPrefix )?.Value;

    /// <summary>
    /// Sets the LockPrefix attribute, saves this file and commits the change in the Stack repository.
    /// Setting the value it already has does nothing.
    /// <para>
    /// The attribute is always written once the prefix has been determined - including when it is
    /// <see cref="StackRepository.DefaultLockPrefix"/>. Its presence is what says "settled": there is no
    /// way back to "not determined", because a client that re-determined it could pick another one and
    /// then lock where no colleague is looking.
    /// </para>
    /// <para>
    /// This is a Stack level setting, so it can only be set on the default World - the same rule that
    /// <see cref="Create"/> enforces when reading.
    /// </para>
    /// <para>
    /// The commit is local: the change reaches the other developers when the Stack is pushed, and until
    /// then they do not know the prefix. Push it as part of the same operation.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="lockPrefix">
    /// A <see cref="StackRepository.IsValidLockPrefix(string?)"/> prefix that the remote actually accepts:
    /// see <see cref="StackRepository.EnsureLockPrefix"/>.
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool SetLockPrefix( IActivityMonitor monitor, string lockPrefix )
    {
        Throw.CheckNotNullArgument( lockPrefix );
        if( !_world.IsDefaultWorld )
        {
            monitor.Error( $"""
                Cannot set the LockPrefix on world '{_world.FullName}'.
                Only the default World can carry it: every World of a Stack locks in the Stack repository,
                so the lock prefix is a Stack level setting.
                """ );
            return false;
        }
        if( !StackRepository.IsValidLockPrefix( lockPrefix ) )
        {
            monitor.Error( $"""
                Invalid LockPrefix "{lockPrefix}".
                {StackRepository.InvalidLockPrefixMessage}
                """ );
            return false;
        }
        if( LockPrefix == lockPrefix )
        {
            monitor.Trace( $"LockPrefix of Stack '{_world.StackName}' is already '{lockPrefix}'." );
            return true;
        }
        using( StartEdit() )
        {
            _root.SetAttributeValue( XNames.LockPrefix, lockPrefix );
        }
        return SaveFile( monitor )
               && _world.Stack.Commit( monitor, $"Set the Stack lock prefix to '{lockPrefix}'." );
    }

    /// <summary>
    /// Gets the &lt;Plugins /&gt; element.
    /// Must not be mutated otherwise a <see cref="InvalidOperationException"/> is raised.
    /// <para>
    /// For advanced scenarii, <see cref="RawEditPlugins(IActivityMonitor, Action{IActivityMonitor, XElement})"/>
    /// can be used.
    /// </para>
    /// </summary>
    public XElement Plugins => _plugins;

    /// <summary>
    /// Gets the &lt;Reference Url="..." /&gt; elements of this world: the other Stacks that this world uses.
    /// They can be direct children of the root or be grouped in an optional &lt;References&gt; element.
    /// <para>
    /// These are refreshed by <see cref="SetReference"/> and <see cref="RemoveReference"/>, so a
    /// <see cref="WorldReference"/> obtained before such an edit is stale.
    /// </para>
    /// <para>
    /// A reference is honored by the "ckli clone" command only: it clones (or checks that it is already cloned)
    /// the referenced Stack next to this one, recursively. The optional DefaultClone attribute (that defaults
    /// to true) drives this and can be overridden by the --with-ref-clone and --without-ref-clone flags.
    /// </para>
    /// <para>
    /// A referenced Stack is public unless it has a Private="true" attribute. A public Stack cannot reference a
    /// private one: this is an error that prevents this world to be loaded.
    /// </para>
    /// </summary>
    public IReadOnlyList<WorldReference> References => _references;

    /// <summary>
    /// Gets &lt;Plugins CompileMode="..." /&gt;.
    /// It must exactly be set to "Debug" or "None", any other value (including the lack of attribute)
    /// is <see cref="PluginCompileMode.Release"/>.
    /// </summary>
    public PluginCompileMode CompileMode
    {
        get
        {
            if( !_compileMode.HasValue )
            {
                _compileMode = _plugins.Attribute( XNames.CompileMode )?.Value switch
                {
                    "Debug" => PluginCompileMode.Debug,
                    "None" => PluginCompileMode.None,
                    _ => PluginCompileMode.Release
                };
            }
            return _compileMode.Value;
        }
    }

    /// <summary>
    /// Reads the &lt;Plugins&gt; section.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>The plugins configuration or null if errors have been detected.</returns>
    public IReadOnlyDictionary<XName,(XElement Config, bool IsDisabled)>? ReadPluginsConfiguration( IActivityMonitor monitor )
    {
        return _pluginsConfiguration ??= DoReadPluginsConfiguration( monitor );
    }

    Dictionary<XName, (XElement Config, bool IsDisabled)>? DoReadPluginsConfiguration( IActivityMonitor monitor )
    {
        bool success = true;
        var config = new Dictionary<XName, (XElement Config, bool IsDisabled)>();
        foreach( var e in _plugins.Elements() )
        {
            var name = e.Name.LocalName;
            if( config.TryGetValue( name, out var exists ) )
            {
                monitor.Error( $"""
                        Duplicate Plugin configuration found:
                        {exists.Config}
                        and:
                        {e}
                        """ );
                success = false;
            }
            else
            {
                config.Add( name, (e, (bool?)e.Attribute( XNames.Disabled ) is true) );
            }
        }
        return success ? config : null;
    }

    /// <summary>
    /// Enables or disables a plugin.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="name">The plugin to enable.</param>
    /// <param name="enable">True to enable, false to disable.</param>
    /// <returns>True on success, false on error.</returns>
    public bool EnablePlugin( IActivityMonitor monitor, string name, bool enable )
    {
        var config = ReadPluginsConfiguration( monitor );
        if( config == null ) return false;
        if( !PluginMachinery.EnsureFullPluginName( monitor, name, out string? shortPluginName, out var longPluginName ) )
        {
            return false;
        }
        XElement? e = config.GetValueOrDefault( name ).Config;
        if( e == null )
        {
            monitor.Error( $"Unable to find Plugin configuration '{shortPluginName}'." );
            return false;
        }
        if( (bool?)_plugins.Attribute( XNames.Disabled ) is true == !enable )
        {
            return true;
        }
        using( StartEdit() )
        {
            e.SetAttributeValue( XNames.Disabled, enable ? null : "true" );
        }
        return SaveFile( monitor )
               && _world.Stack.Commit( monitor, $"{(enable ? "En" : "Dis")}abling '{shortPluginName}' plugin." );
    }

    /// <summary>
    /// Finds the <see cref="References"/> that match a stack name or url.
    /// <para>
    /// The <paramref name="nameOrUrl"/> can be the reference url, the referenced repository name ("XXX-Stack")
    /// or the stack name ("XXX"). Comparisons are case insensitive.
    /// </para>
    /// <para>
    /// More than one element can be returned when 2 references share the same stack name (on 2 different
    /// hosts): only the url can disambiguate them.
    /// </para>
    /// </summary>
    /// <param name="nameOrUrl">The reference url, repository name or stack name.</param>
    /// <returns>The matching references (may be empty).</returns>
    public IReadOnlyList<WorldReference> FindReferences( string nameOrUrl )
    {
        Throw.CheckNotNullOrWhiteSpaceArgument( nameOrUrl );
        return _references.Where( r => r.Match( nameOrUrl ) ).ToList();
    }

    /// <summary>
    /// Creates or updates a &lt;Reference Url="..." /&gt; element, saves this file and commits the change
    /// in the Stack repository.
    /// <para>
    /// This merges: a null <paramref name="defaultClone"/>, <paramref name="isPrivate"/> or <paramref name="ltsName"/>
    /// leaves the corresponding attribute as it is (absent when the reference is created). Since the 2 booleans default
    /// to true and false respectively, a true <paramref name="defaultClone"/> and a false <paramref name="isPrivate"/>
    /// remove them. LTSName has no default value: the empty string removes it.
    /// </para>
    /// <para>
    /// A new element is added to the last &lt;References&gt; element when this file has one, as a direct child
    /// of the root otherwise.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="url">The referenced Stack url.</param>
    /// <param name="defaultClone">The DefaultClone attribute value (null to leave it as it is).</param>
    /// <param name="isPrivate">The Private attribute value (null to leave it as it is).</param>
    /// <param name="ltsName">
    /// The LTSName attribute value: a valid <see cref="WorldName.IsValidLTSName(ReadOnlySpan{char})"/>, the empty
    /// string to remove the attribute, or null to leave it as it is.
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool SetReference( IActivityMonitor monitor, Uri url, bool? defaultClone, bool? isPrivate, string? ltsName = null )
    {
        GitRepositoryKey.ThrowArgumentExceptionOnInvalidUrl( url );
        Throw.CheckArgument( ltsName == null || ltsName.Length == 0 || WorldName.IsValidLTSName( ltsName ) );

        var found = FindReferences( url.ToString() );
        if( found.Count > 1 )
        {
            monitor.Error( $"""
                Duplicate <Reference Url="{url}" /> found in world '{_world.FullName}':
                {found.Select( r => r.ToString() ).Concatenate( Environment.NewLine )}
                They must be manually fixed.
                """ );
            return false;
        }
        var e = found.Count == 1 ? found[0].XElement : null;
        // A public Stack cannot reference a private one: ReadReferences throws on this, so writing it
        // would produce a world definition file that can no more be loaded (and no more be fixed by
        // the "ckli world reference remove" command).
        bool willBePrivate = isPrivate ?? (found.Count == 1 && found[0].IsPrivate);
        if( willBePrivate && _world.Stack.IsPublic )
        {
            monitor.Error( $"""
                Cannot reference the private Stack '{url}': the Stack '{_world.Stack.StackName}' is public
                and a public Stack cannot reference a private one.
                """ );
            return false;
        }
        using( StartEdit() )
        {
            if( e == null )
            {
                e = new XElement( XNames.Reference, new XAttribute( XNames.Url, url.ToString() ) );
                // Keeps the existing grouping: the last <References> element when there is one.
                var group = _root.Elements( XNames.References ).LastOrDefault() ?? _root;
                group.Add( e );
            }
            if( defaultClone.HasValue )
            {
                e.SetAttributeValue( XNames.DefaultClone, defaultClone.Value ? null : "false" );
            }
            if( isPrivate.HasValue )
            {
                e.SetAttributeValue( XNames.Private, isPrivate.Value ? "true" : null );
            }
            if( ltsName != null )
            {
                e.SetAttributeValue( XNames.LTSName, ltsName.Length == 0 ? null : ltsName );
            }
            RefreshReferences();
        }
        return SaveFile( monitor )
               && _world.Stack.Commit( monitor, $"Set reference to Stack '{url}' in world '{_world.FullName}'." );
    }

    /// <summary>
    /// Removes a &lt;Reference /&gt; element, saves this file and commits the change in the Stack repository.
    /// <para>
    /// When no reference matches, a warning is emitted and true is returned: removing a reference is idempotent.
    /// A &lt;References&gt; element that becomes empty is removed.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="nameOrUrl">The reference url, repository name or stack name (see <see cref="FindReferences(string)"/>).</param>
    /// <returns>True on success, false on error.</returns>
    public bool RemoveReference( IActivityMonitor monitor, string nameOrUrl )
    {
        var found = FindReferences( nameOrUrl );
        if( found.Count == 0 )
        {
            // Removing is idempotent: this is not a warning.
            monitor.Info( ScreenType.ScreenTag, $"No <Reference /> matching '{nameOrUrl}' in world '{_world.FullName}': nothing to remove." );
            return true;
        }
        if( found.Count > 1 )
        {
            monitor.Error( $"""
                '{nameOrUrl}' matches {found.Count} references in world '{_world.FullName}':
                {found.Select( r => r.ToString() ).Concatenate( Environment.NewLine )}
                Their url must be used to remove one of them.
                """ );
            return false;
        }
        // Match answers false when the Url attribute is missing, so a found reference has a RawUrl.
        var e = found[0].XElement;
        var url = found[0].RawUrl!;
        using( StartEdit() )
        {
            var parent = e.Parent;
            Throw.DebugAssert( parent != null );
            e.Remove();
            // Mirrors RemoveRepository( removeEmptyFolder: true ): a <References> group that has nothing
            // left in it is removed.
            if( parent != _root && !parent.HasElements )
            {
                parent.Remove();
            }
            RefreshReferences();
        }
        return SaveFile( monitor )
               && _world.Stack.Commit( monitor, $"Removed reference to Stack '{url}' from world '{_world.FullName}'." );
    }

    /// <summary>
    /// Records the published profiles of some <see cref="References"/> for a branch of this world (as
    /// <see cref="WorldReference.Profiles"/>), saves this file and commits the change in the Stack repository.
    /// <para>
    /// A null version removes the record of the branch. When nothing changes, nothing is saved nor committed.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="versionBranchName">
    /// The version side name of the branch: the empty string for the root one, "alpha".."zulu" or "explo/{name}".
    /// </param>
    /// <param name="profiles">
    /// The references and their profile versions. The references must be current ones of <see cref="References"/>.
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool SetReferenceProfiles( IActivityMonitor monitor,
                                      string versionBranchName,
                                      IEnumerable<(WorldReference Reference, TimeVersion? Version)> profiles )
    {
        Throw.CheckNotNullArgument( versionBranchName );
        Throw.CheckArgument( versionBranchName.Length == 0 || !string.IsNullOrWhiteSpace( versionBranchName ) );
        Throw.CheckNotNullArgument( profiles );
        var changes = profiles.ToList();
        Throw.CheckArgument( "The references must be current ones.", changes.All( c => _references.Contains( c.Reference ) ) );
        bool changed = false;
        using( StartEdit() )
        {
            foreach( var (r, version ) in changes )
            {
                changed |= SetProfile( r.XElement, versionBranchName, version );
            }
            if( changed ) RefreshReferences();
        }
        if( !changed ) return true;
        var branch = versionBranchName.Length == 0 ? "the root branch" : $"branch '{versionBranchName}'";
        return SaveFile( monitor )
               && _world.Stack.Commit( monitor, $"Recorded the profiles of the World References of {branch} in world '{_world.FullName}'." );

        static bool SetProfile( XElement reference, string versionBranchName, TimeVersion? version )
        {
            var e = FindProfile( reference, versionBranchName );
            if( version == null )
            {
                if( e == null ) return false;
                e.Remove();
                return true;
            }
            var v = version.ToString();
            if( e == null )
            {
                e = new XElement( XNames.Profile );
                if( versionBranchName.Length > 0 ) e.SetAttributeValue( XNames.Branch, versionBranchName );
                e.SetAttributeValue( XNames.Version, v );
                // The root branch comes first.
                if( versionBranchName.Length == 0 ) reference.AddFirst( e );
                else reference.Add( e );
                return true;
            }
            if( e.Attribute( XNames.Version )?.Value == v ) return false;
            e.SetAttributeValue( XNames.Version, v );
            return true;
        }
    }

    /// <summary>
    /// Removes the recorded profiles of a branch of this world from all the <see cref="References"/> (see
    /// <see cref="WorldReference.Profiles"/>). This is called when the branch is closed.
    /// <para>
    /// This file is not saved here: it is saved and committed when the Stack is closed, with the other changes of
    /// the command (see <see cref="IsDirty"/>).
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="versionBranchName">The version side name of the branch ("alpha".."zulu" or "explo/{name}").</param>
    /// <returns>The number of removed profiles.</returns>
    public int RemoveReferenceProfiles( IActivityMonitor monitor, string versionBranchName )
    {
        Throw.CheckNotNullOrWhiteSpaceArgument( versionBranchName );
        var toRemove = _references.Select( r => FindProfile( r.XElement, versionBranchName ) )
                                  .Where( e => e != null )
                                  .ToList();
        if( toRemove.Count > 0 )
        {
            using( StartEdit() )
            {
                foreach( var e in toRemove ) e!.Remove();
                RefreshReferences();
            }
            monitor.Info( $"Removed the {toRemove.Count} recorded profile(s) of branch '{versionBranchName}' from the World References." );
        }
        return toRemove.Count;
    }

    static XElement? FindProfile( XElement reference, string versionBranchName )
    {
        return reference.Elements( XNames.Profile )
                        .FirstOrDefault( p => (p.Attribute( XNames.Branch )?.Value ?? "") == versionBranchName );
    }

    void RefreshReferences()
    {
        Throw.DebugAssert( _allowEdit );
        _references.Clear();
        _references.AddRange( CollectReferences( _root ) );
    }

    /// <summary>
    /// Shallow and quick analysis of the &lt;Folder&gt; and &lt;Repository&gt; elements that
    /// checks the unicity of "Path" and "Url" attribute.
    /// <para>
    /// The sort order of this list drives the <see cref="Repo.Index"/> that is used by <see cref="RepoPluginBase{T}"/>
    /// to associate extra information to the Repo.
    /// By default this list keeps the order of the definition file. This can be changed by the static <see cref="RepoOrder"/>
    /// configuration (this is currently unused).
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>The layout of the repositories or null if errors have been detected.</returns>
    public IReadOnlyList<World.RepoLayout>? ReadLayout( IActivityMonitor monitor )
    {
        return _layout ??= GetRepositoryLayout( monitor, _root, _world );
    }

    /// <summary>
    /// Enables low level direct manipulation of the <see cref="Plugins"/>.
    /// Should be used with care.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="editor">The editor function to apply.</param>
    public void RawEditPlugins( IActivityMonitor monitor, Action<IActivityMonitor,XElement> editor )
    {
        using( StartEdit() )
        {
            editor( monitor, _plugins );
        }
    }

    /// <summary>
    /// Gets whether this file has been modified (<see cref="SaveFile(IActivityMonitor)"/> will be
    /// called by <see cref="StackRepository.Close(IActivityMonitor)"/>).
    /// </summary>
    public bool IsDirty => _isDirty;

    /// <summary>
    /// Saves this file if <see cref="IsDirty"/> is true otherwise does nothing.
    /// <para>
    /// This should rarely be called directly: <see cref="StackRepository.Close(IActivityMonitor)"/> automatically
    /// saves its <see cref="World.DefinitionFile"/> if it has been modified.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <returns>True on success, false on error.</returns>
    public bool SaveFile( IActivityMonitor monitor )
    {
        Throw.CheckState( "The definition file is being edited.", !_allowEdit );
        if( _isDirty )
        {
            var path = _world.XmlDescriptionFilePath;
            try
            {
                _root.Document!.SafeSave( path );
                _isDirty = false;
                monitor.Trace( $"File '{path.LastPart}' saved." );
                if( _layout != null )
                {
                    // Reloading the layout to honor sort and also to double check
                    // that everything is fine.
                    // We keep the container and change its content.
                    var newLayout = GetRepositoryLayout( monitor, _root, _world );
                    if( newLayout == null ) return false;
                    _layout.Clear();
                    _layout.AddRange( newLayout );
                }
            }
            catch( Exception ex )
            {
                monitor.Error( $"While saving '{path}'.", ex );
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Gets or sets an optional transformer of the &lt;Repository Url="..." /&gt; value.
    /// <para>
    /// This is mainly for tests. Note that this is applied when loading the xml file definition:
    /// the in-memory representation is no more the same as the file. Saving the definition
    /// file is required for the file to be updated with the transformations.
    /// </para>
    /// </summary>
    public static Func<IActivityMonitor, string, string>? RepositoryUrlHook
    {
        get => _repositoryUrlHook;
        set => _repositoryUrlHook = value;
    }

    /// <summary>
    /// Checks whether a &lt;Folder Name="..." /&gt; is valid.
    /// </summary>
    /// <param name="name">Folder name.</param>
    /// <returns>Name validity.</returns>
    public static bool IsValidFolderName( string? name )
    {
        var sName = name.AsSpan().Trim();
        return sName.Length > 0 && FileUtil.IndexOfInvalidFileNameChars( sName ) < 0;
    }

    // World.XifLayout uses this before multiple calls to Remove/AddRepository.
    internal IDisposable StartEdit()
    {
        Throw.DebugAssert( !_allowEdit );
        _allowEdit = true;
        return Util.CreateDisposableAction( () => _allowEdit = false );
    }

    internal void SetPluginCompileMode( IActivityMonitor monitor, PluginCompileMode mode )
    {
        using( StartEdit() )
        {
            _plugins.SetAttributeValue( XNames.CompileMode, mode != PluginCompileMode.Release ? mode.ToString() : null );
            _compileMode = mode;
        }
    }

    /// <summary>
    /// Sets the "CKliVersion" attribute of the <see cref="XmlRoot"/>. This is called by the one-time migration
    /// to the $(CKliVersion) property (it transfers the implicit pin that a LTS world's literal
    /// &lt;PackageVersion Include="CKli.Plugins.Core" /&gt; used to carry) and by "ckli world lts create".
    /// <para>
    /// The caller has checked that <paramref name="version"/> is the running CKli's one: a pin that is not
    /// satisfied would make every subsequent command fail to even load this file.
    /// </para>
    /// </summary>
    internal void EnsurePinnedCKliVersion( IActivityMonitor monitor, SVersion version )
    {
        // "World" alone is the LocalWorldName property of this type: the CKli.Core.World class must be named.
        Throw.DebugAssert( version == CKli.Core.World.CKliVersion.Version || CKli.Core.World.CKliVersion.Version == SVersion.ZeroVersion );
        if( _pinnedCKliVersion == version ) return;
        monitor.Info( $"Pinning world '{_world.FullName}' to CKli version '{version}'." );
        using( StartEdit() )
        {
            _root.SetAttributeValue( XNames.CKliVersion, version.ToString() );
            _pinnedCKliVersion = version;
            _pinnedCKliVersionRead = true;
        }
    }

    internal void EnsurePluginConfiguration( IActivityMonitor monitor, string shortPluginName )
    {
        var config = Plugins.Elements().FirstOrDefault( e => e.Name.LocalName.Equals( shortPluginName, StringComparison.OrdinalIgnoreCase ) );
        if( config == null )
        {
            using( StartEdit() )
            {
                Plugins.Add( new XElement( shortPluginName ) );
                _pluginsConfiguration = null;
            }
        }
    }

    internal void RemovePluginConfiguration( IActivityMonitor monitor, string shortPluginName )
    {
        // Take no risk, don't use the _pluginsConfiguration: analyze the xml (case insensitively) to find the configurations.
        var filter = (XElement e) => e.Name.LocalName.Equals( shortPluginName, StringComparison.OrdinalIgnoreCase );
        var allConfigs = _root.Descendants( XNames.Repository ).SelectMany( r => r.Elements().Where( filter ) )
                              .Concat( Plugins.Elements().Where( filter ) )
                              .ToList();

        if( allConfigs.Count > 0 )
        {
            using( StartEdit() )
            {
                allConfigs.Remove();
                _pluginsConfiguration = null;
            }
        }
    }

    /// <summary>
    /// Called by <see cref="World.AddRepositoryAsync"/> and <see cref="World.XifLayout(IActivityMonitor)"/> (StartEdit is already called).
    /// </summary>
    internal bool AddRepository( IActivityMonitor monitor, IEnumerable<string> folders, Uri uri, XElement? element )
    {
        Throw.DebugAssert( folders.All( IsValidFolderName ) );
        Throw.DebugAssert( GitRepositoryKey.GetRepositoryUrlError( uri ) == null );

        // Element is provided when:
        // - called by Xif and the repository must move.
        // - AddRepositoryAsync (RepoAddedEvent may have edited it).
        var isEditingAbove = _allowEdit;
        element ??= CreateDefaultRepositoryElement( monitor, uri );

        using( isEditingAbove ? null : StartEdit() )
        {
            XElement folder = EnsureFolder( folders, _root );
            folder.Add( element );
        }
        return isEditingAbove || SaveFile( monitor );

        static XElement EnsureFolder( IEnumerable<string> folders, XElement root )
        {
            XElement existing = root;
            bool found = true;
            var e = folders.GetEnumerator();
            while( e.MoveNext() )
            {
                var f = existing.Elements( XNames.Folder )
                                .FirstOrDefault( f => f.Attributes()
                                                       .Any( a => a.Name == XNames.Name
                                                                  && a.Value.Equals( e.Current, StringComparison.OrdinalIgnoreCase ) ) );
                if( f == null )
                {
                    found = false;
                    break;
                }
                existing = f;
            }
            if( !found )
            {
                do
                {
                    var newOne = new XElement( XNames.Folder, new XAttribute( XNames.Name, e.Current ) );
                    var nextName = existing.Elements( XNames.Folder ).FirstOrDefault( x => x.Attribute( XNames.Name )!.Value.CompareTo( e.Current ) > 0 );
                    if( nextName != null )
                    {
                        nextName.AddBeforeSelf( newOne );
                    }
                    else
                    {
                        existing.Add( newOne );
                    }
                    existing = newOne;
                }
                while( e.MoveNext() );
            }
            return existing;
        }
    }

    internal XElement CreateDefaultRepositoryElement( IActivityMonitor monitor, Uri uri )
    {
        // When element must be created, it only has a normalized url.
        // For the "Repository Proxy" url, it is the name of the Repo (the path.LastPart) in the Stack.LocalProxyRepositoriesPath.
        return new XElement( XNames.Repository, new XAttribute( XNames.Url, NormalizeRepositoryProxyUrl( monitor, uri ) ) );
    }

    /// <summary>
    /// Called by <see cref="World.RemoveRepository"/> and <see cref="World.XifLayout(IActivityMonitor)"/> (StartEdit is already called).
    /// </summary>
    internal bool RemoveRepository( IActivityMonitor monitor, Uri uri, bool removeEmptyFolder )
    {
        Throw.DebugAssert( _layout != null );

        string urlValue = NormalizeRepositoryProxyUrl( monitor, uri );
        var node = _root.Descendants( XNames.Repository )
                        .FirstOrDefault( e => e.Attribute( XNames.Url )?.Value == urlValue );
        if( node == null )
        {
            monitor.Error( $"""
                Unable to find <Repository Url="{uri}" /> in '{_world.FullName}' definition file:
                {_root}
                """ );
            return false;
        }
        var isEditingAbove = _allowEdit;
        using( isEditingAbove ? null : StartEdit() )
        {
            var parent = node.Parent;
            Throw.DebugAssert( parent != null );
            node.Remove();
            if( removeEmptyFolder )
            {
                while( parent != _root && !parent.HasElements )
                {
                    var toRemove = parent;
                    parent = parent.Parent;
                    Throw.DebugAssert( parent != null );
                    toRemove.Remove();
                }
            }
        }
        return isEditingAbove || SaveFile( monitor );
    }

    string NormalizeRepositoryProxyUrl( IActivityMonitor monitor, Uri uri )
    {
        string? urlValue = null;
        if( uri.IsFile
            && !_world.Stack.LocalProxyRepositoriesPath.IsEmptyPath )
        {
            var local = new NormalizedPath( uri.LocalPath );
            if( local.StartsWith( _world.Stack.LocalProxyRepositoriesPath ) )
            {
                urlValue = local.LastPart;
                monitor.Trace( $"Automatic Repository Proxy rewrite for '{uri}'." );
            }
        }
        urlValue ??= uri.ToString();
        return urlValue;
    }

    internal void RemoveEmptyFolders()
    {
        Throw.DebugAssert( _allowEdit );
        _root.Descendants( XNames.Folder ).Where( e => !e.HasElements ).Remove();
    }

    internal static WorldDefinitionFile Create( IActivityMonitor monitor, LocalWorldName world, XElement root )
    {
        CheckLockPrefix( world, root );
        var plugins = root.Ensure( XNames.Plugins, addFirst: true );
        if( _repositoryUrlHook != null )
        {
            foreach( var a in root.Descendants( XNames.Repository ).Attributes( XNames.Url ) )
            {
                if( a.Value != null ) a.Value = _repositoryUrlHook( monitor, a.Value );
            }
        }
        return new WorldDefinitionFile( world, root, plugins, ReadReferences( monitor, world, root ) );
    }

    /// <summary>
    /// Validates the optional LockPrefix attribute: an invalid one throws and this prevents the world to be
    /// loaded, like the &lt;Reference /&gt; attributes (see <see cref="ReadReferences"/>).
    /// <para>
    /// Failing here is the point: the lock prefix is what every client must agree on, so a Stack that states
    /// an unusable one - or a LTS World that carries a second, divergeable copy of it - must be fixed rather
    /// than silently fall back to the default while another client uses the stated one.
    /// </para>
    /// </summary>
    static void CheckLockPrefix( LocalWorldName world, XElement root )
    {
        var lockPrefix = root.Attribute( XNames.LockPrefix )?.Value;
        if( lockPrefix == null ) return;
        if( !world.IsDefaultWorld )
        {
            Throw.CKException( $"""
                Invalid LockPrefix="{lockPrefix}" attribute on world '{world.FullName}'.
                Only the default World can carry it: every World of a Stack locks in the Stack repository, so
                the lock prefix is a Stack level setting. Remove it from this file: the default World's one
                applies to this World as well.
                """ );
        }
        if( !StackRepository.IsValidLockPrefix( lockPrefix ) )
        {
            Throw.CKException( $"""
                Invalid LockPrefix="{lockPrefix}" attribute on world '{world.FullName}'.
                {StackRepository.InvalidLockPrefixMessage}
                """ );
        }
    }

    /// <summary>
    /// Collects the &lt;Reference /&gt; elements in document order without any validation.
    /// This is used to refresh the <see cref="References"/> after an edit: the file has necessarily
    /// been loaded (and validated) by <see cref="ReadReferences"/> before any edit can occur.
    /// </summary>
    static IEnumerable<WorldReference> CollectReferences( XElement root )
    {
        foreach( var e in root.Elements() )
        {
            if( e.Name == XNames.Reference )
            {
                yield return new WorldReference( e );
            }
            else if( e.Name == XNames.References )
            {
                foreach( var r in e.Elements( XNames.Reference ) )
                {
                    yield return new WorldReference( r );
                }
            }
        }
    }

    /// <summary>
    /// Collects the &lt;Reference /&gt; elements (direct children of the root or children of the optional
    /// &lt;References&gt; element) and validates their attributes: an invalid one throws and this prevents
    /// the world to be loaded.
    /// </summary>
    static List<WorldReference> ReadReferences( IActivityMonitor monitor, LocalWorldName world, XElement root )
    {
        List<WorldReference>? references = null;
        foreach( var e in root.Elements() )
        {
            if( e.Name == XNames.Reference )
            {
                Add( world, e, ref references );
            }
            else if( e.Name == XNames.References )
            {
                foreach( var r in e.Elements() )
                {
                    if( r.Name != XNames.Reference )
                    {
                        monitor.Warn( $"""
                            Unexpected element:
                            {r}
                            Only <Reference Url="..." /> is handled in <References>. Element is ignored.
                            """ );
                    }
                    else
                    {
                        Add( world, r, ref references );
                    }
                }
            }
        }
        return references ?? new List<WorldReference>();

        static void Add( LocalWorldName world, XElement e, ref List<WorldReference>? references )
        {
            // The WorldReference constructor reads the 2 optional boolean attributes: an invalid value throws
            // there (the world cannot be loaded) instead of failing later in a command that consumes them.
            var r = new WorldReference( e );
            // The optional LTSName has no default value (when absent, the referenced Stack's default world is
            // the one that is used) but an invalid one must not reach any consumer.
            if( r.LTSName != null && !WorldName.IsValidLTSName( r.LTSName ) )
            {
                Throw.CKException( $"""
                    Invalid element:
                    {e}
                    Invalid LTSName="{r.LTSName}". {InvalidLTSNameMessage}
                    """ );
            }
            if( r.IsPrivate && world.Stack.IsPublic )
            {
                Throw.CKException( $"""
                    Invalid element:
                    {e}
                    A public Stack cannot reference a private one.
                    """ );
            }
            references ??= new List<WorldReference>();
            references.Add( r );
        }
    }

    static List<World.RepoLayout>? GetRepositoryLayout( IActivityMonitor monitor,
                                                        XElement root,
                                                        LocalWorldName world )
    {
        var list = new List<World.RepoLayout>();
        bool hasError = false;

        NormalizedPath worldRoot = world.WorldRoot;
        Process( monitor, root, world, worldRoot, list, isRoot: true, ref hasError );
        if( hasError ) return null;
        var uniqueCheck = new Dictionary<string,Uri>();
        var uniquePath = new HashSet<NormalizedPath>();
        var uniqueUrl = new HashSet<Uri>();
        foreach( var (url, _, path) in list )
        {
            // These 2 checks guaranties that path <-> url is unique
            // and that repo name (the path.LastPart) is also unique.
            if( !uniqueCheck.TryAdd( path, url ) )
            {
                if( url == uniqueCheck[path] )
                {
                    monitor.Error( $"Duplicate found: the repository '{path}' -> '{url}' definition must occur only once." );
                }
                else
                {
                    monitor.Error( $"Path '{path}' is associated to both '{url}' and '{uniqueCheck[path]}'." );
                }
                hasError = true;
            }
            if( !uniqueUrl.Add( url ) )
            {
                monitor.Error( $"Repository with Url '{url}' occurs more than once." );
                hasError = true;
            }
            else
            {
                if( path.Parts.Count > 1 )
                {
                    var repoName = $"repository name '{path.LastPart}'";
                    if( !uniqueCheck.TryAdd( repoName, url ) )
                    {
                        monitor.Error( $"Repository url '{url}' and '{uniqueCheck[path]}' have the same '{repoName}'." );
                        hasError = true;
                    }
                }
            }
        }
        if( hasError ) return null;
        if( RepoOrder == LayoutRepoOrder.Path )
        {
            list.Sort( ( e1, e2 ) => e1.Path.Path.AsSpan( worldRoot.Path.Length ).CompareTo( e2.Path.Path.AsSpan( worldRoot.Path.Length ), StringComparison.OrdinalIgnoreCase ) );
        }
        else if( RepoOrder == LayoutRepoOrder.Name )
        {
            list.Sort( ( e1, e2 ) => StringComparer.OrdinalIgnoreCase.Compare( e1.Path.LastPart, e2.Path.LastPart ) );
        }
        return list;

        static void Process( IActivityMonitor monitor,
                             XElement e,
                             LocalWorldName world,
                             in NormalizedPath p,
                             List<World.RepoLayout> list,
                             bool isRoot,
                             ref bool hasError )
        {
            foreach( var c in e.Elements() )
            {
                var eN = c.Name.LocalName;
                if( eN == XNames.Folder.LocalName )
                {
                    string? name = c.Attribute( XNames.Name )?.Value;
                    if( !IsValidFolderName( name ) )
                    {
                        monitor.Error( $"""
                                        Invalid element:
                                        {c}
                                        Attribute Name="..." is missing or invalid.
                                        """ );
                        hasError = true;
                    }
                    else if( !c.HasElements )
                    {
                        monitor.Warn( $"""
                                        Invalid element:
                                        {c}
                                        Is empty. Element is ignored.
                                        """ );
                    }
                    else
                    {
                        Process( monitor, c, world, p.AppendPart( name ), list, isRoot: false, ref hasError );
                    }
                }
                else if( eN == XNames.Repository.LocalName )
                {
                    var aUrl = c.Attribute( XNames.Url );
                    if( aUrl == null )
                    {
                        monitor.Error( $"""
                                        Invalid element:
                                        {c}
                                        Attribute Url="..." is missing.
                                        """ );
                        hasError = true;
                    }
                    else
                    {
                        if( !Uri.TryCreate( aUrl.Value, UriKind.Absolute, out Uri? url ) )
                        {
                            // The Url is not an url.
                            // Enter "Repositories Proxy" mode.
                            if( !world.Stack.LocalProxyRepositoriesPath.IsEmptyPath )
                            {
                                bool foundMapping = false;
                                if( IsValidFolderName( aUrl.Value ) )
                                {
                                    var candidate = world.Stack.LocalProxyRepositoriesPath.AppendPart( aUrl.Value );
                                    if( Directory.Exists( candidate ) )
                                    {
                                        url = new Uri( candidate );
                                        monitor.Trace( $"Automatic Repository Proxy mapping of Url=\"{aUrl.Value}\" to '{url}'." );
                                        foundMapping = true;
                                    }
                                }
                                if( !foundMapping )
                                {
                                    monitor.Error( $"""
                                                Invalid element:
                                                {c}
                                                The Url="{url}" cannot be mapped to any folder in the local proxy repository.
                                                {world.Stack.LocalProxyRepositoriesPath} contains the directories:
                                                {Directory.EnumerateDirectories( world.Stack.LocalProxyRepositoriesPath ).Concatenate()}
                                                """ );
                                    hasError = true;
                                }
                            }
                            else
                            {
                                monitor.Error( $"""
                                                Invalid element:
                                                {c}
                                                The Url="{url}" is not a valid url.
                                                """ );
                                hasError = true;
                            }
                        }
                        if( url != null )
                        {
                            // This removes any trailing .git, checks that no ?query part exists
                            // and extracts a necessarily valid repoName.
                            var urlError = GitRepositoryKey.GetRepositoryUrlError( url );
                            if( urlError != null )
                            {
                                monitor.Error( urlError );
                                hasError = true;
                            }
                            else
                            {
                                var repoName = Path.GetFileName( url.ToString().AsSpan() );
                                list.Add( new World.RepoLayout( url, c, p.AppendPart( new string( repoName ) ) ) );
                            }
                        }
                    }
                }
                else if( eN != XNames.Plugins.LocalName
                         // The references (see ReadReferences) are not part of the layout: they are
                         // handled by the "ckli clone" command only.
                         && !(isRoot && (eN == XNames.References.LocalName || eN == XNames.Reference.LocalName)) )
                {
                    monitor.Warn( $"""
                        Unexpected element:
                        {c}
                        Only <Plugins />, <References />, <Reference Url="..." />, <Folder Name="..."> ... </Folder>
                        and <Repository Url="..." /> are handled. Element is ignored.
                        """ );
                }
            }
        }

    }
}
