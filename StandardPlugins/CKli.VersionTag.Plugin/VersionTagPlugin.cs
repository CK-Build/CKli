using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Core;
using CKli.ShallowSolution.Plugin;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// Handles version tags for a <see cref="Repo"/>.
/// </summary>
[CommandNamespace( "version",
    """
    The version tags: "version bump" declares the version a repository will produce next (a "+fake"
    tag, a starting version and not a floor), "version deprecate" marks a published version as deprecated
    and propagates it to its consumers, and "version cleanup" removes the packages of the expired
    deprecations from the feeds.
    """,
    Summary = "The version tags: bumping, deprecating and cleaning up the expired deprecations.",
    HelpUrl = "https://github.com/CK-Build/CKli/blob/stable/StandardPlugins/CKli.VersionTag.Plugin/README.md#commands" )]
public sealed partial class VersionTagPlugin : PrimaryRepoPlugin<VersionTagInfo>, BranchModel.Plugin.ITagCommitProvider
{
    readonly ArtifactHandlerPlugin _artifactHandlerPlugin;
    readonly BranchModelPlugin _branchModel;
    readonly bool _autoFixRemovableTag;
    readonly bool _removeUselessFakeTag;
    ReleaseDatabase? _releaseDatabase;
    PackageBounds? _externalPackages;


    /// <summary>
    /// Initializes a new <see cref="VersionTagPlugin"/>.
    /// </summary>
    /// <param name="primaryContext">The CKli plugin context.</param>
    /// <param name="artifactHandler">The artifact handler plugin.</param>
    /// <param name="branchModel">The branch model plugin.</param>
    public VersionTagPlugin( PrimaryPluginContext primaryContext,
                             ArtifactHandlerPlugin artifactHandler,
                             BranchModelPlugin branchModel )
        : base( primaryContext )
    {
        World.Events.PluginInfo += PluginInfoRequested;
        World.Events.Issue += IssueRequested;
        World.Events.CreateLTS.Sync += LTSCreated;
        _artifactHandlerPlugin = artifactHandler;
        _branchModel = branchModel;
        branchModel.SetTagCommitProvider( this );
        _autoFixRemovableTag = (bool?)primaryContext.Configuration.XElement.Attribute( XNames.AutoFixRemovableTag ) ?? false;
        _removeUselessFakeTag = (bool?)primaryContext.Configuration.XElement.Attribute( XNames.RemoveUselessFakeTag ) ?? false;
    }

    internal bool AutoFixRemovableTag => _autoFixRemovableTag;

    void PluginInfoRequested( PluginInfoEventArgs e )
    {
        var s = e.ScreenType;
        IRenderable message; 
        if( _autoFixRemovableTag )
        {
            message = s.Text( nameof( XNames.AutoFixRemovableTag ), foreColor: ConsoleColor.Green )
                       .AddRight( s.Text( "is true: version tags that can be removed (because they are deprecated or invalid) are automatically deleted." )
                                   .Box( marginLeft: 1 ) );
        }
        else
        {
            message = s.Text( nameof( XNames.AutoFixRemovableTag ), foreColor: ConsoleColor.DarkGray )
                       .AddRight( s.Text( """is false (the default): version tags that can be removed are removed by "ckli issue --fix".""" )
                                   .Box( marginLeft: 1 ) );
        }
        e.AddMessage( PrimaryPluginContext, message );
        if( _removeUselessFakeTag )
        {
            message = s.Text( nameof( XNames.RemoveUselessFakeTag ), foreColor: ConsoleColor.Green )
                       .AddRight( s.Text( "is true: +fake version tags that are published are automatically deleted." )
                                   .Box( marginLeft: 1 ) );
        }
        else
        {
            message = s.Text( nameof( XNames.RemoveUselessFakeTag ), foreColor: ConsoleColor.DarkGray )
                       .AddRight( s.Text( """is false (the default). The +fake version tags that are published are removed by "ckli issue --fix".""" )
                                   .Box( marginLeft: 1 ) );
        }
        e.AddMessage( PrimaryPluginContext, message );
        AddDeprecationPolicyInfo( e );
    }

    /// <inheritdoc />
    protected override Task<bool?> OnPluginSetAsync( IActivityMonitor monitor,
                                                     PluginInfo? pluginInfo,
                                                     string attributeName,
                                                     string? attributeValue )
    {
        bool? result = null;
        if( attributeName.Equals( XNames.AutoFixRemovableTag.LocalName, StringComparison.OrdinalIgnoreCase ) )
        {
            result = PrimaryPluginContext.Configuration.SetBooleanAttribute( monitor, XNames.AutoFixRemovableTag, attributeValue );
        }
        else if( attributeName.Equals( XNames.RemoveUselessFakeTag.LocalName, StringComparison.OrdinalIgnoreCase ) )
        {
            result = PrimaryPluginContext.Configuration.SetBooleanAttribute( monitor, XNames.RemoveUselessFakeTag, attributeValue );
        }
        else
        {
            result = OnDeprecationPolicySet( monitor, attributeName, attributeValue );
        }
        return Task.FromResult( result );
    }

    void IssueRequested( IssueEventArgs e )
    {
        var monitor = e.Monitor;
        foreach( var r in e.Repos )
        {
            var info = Get( monitor, r );
            info.CollectIssues( monitor, e.ScreenType, e.Add );
            CollectAbandonedBranchFakesIssue( monitor, info, e.ScreenType, e.Add );
        }
    }

    ITagCommit? ITagCommitProvider.GetCommit( IActivityMonitor monitor, HotBranch branch, bool allowCI )
    {
        var info = GetWithoutIssue( monitor, branch.Repo );
        if( info == null ) return null;

        Throw.DebugAssert( "HotZone is not null (and we have a LastStable).", !info.HasIssue );
        Throw.DebugAssert( "The branch exists.", branch.Exists );

        var b = (allowCI ? branch.GitDevBranch : null) ?? branch.GitBranch;
        var t = info.HotZone.GetRequiredTagCommitTree( monitor, b );
        if( t == null ) return null;
        var tc = t.GetLastBuildWithFallback( branch.BranchName, allowCI ).Commit;
        if( allowCI && tc.CIVersion != tc.Version )
        {
            return ITagCommit.Create( tc.Repo, tc.CIVersion, tc.Commit );
        }
        return tc;
    }

    /// <summary>
    /// Sets <see cref="XNames.InfVersion"/> for a Repo.
    /// This must be called before the <see cref="VersionTagInfo"/> for the Repo is obtained.
    /// This is required for .Net 8 migration. This can be removed one day. 
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository.</param>
    /// <param name="inf">The new InfVersion (or null to remove it).</param>
    /// <returns>True on success, false on error.</returns>
    public bool SetInfVersion( IActivityMonitor monitor, Repo repo, SVersion? inf )
    {
        Throw.CheckArgument( inf == null || inf.IsValid );
        Throw.CheckState( !HasRepoInfoBeenCreated( repo ) );
        return DoSetInfVersion( monitor, repo, inf );
    }

    bool DoSetInfVersion( IActivityMonitor monitor, Repo repo, SVersion? inf )
    {
        return PrimaryPluginContext.GetConfigurationFor( repo )
                                   .Edit( monitor, ( monitor, e ) =>
                                   {
                                       e.SetAttributeValue( XNames.InfVersion, inf?.ToString() );
                                       // Initially this was a MinVersion: removes it if any.
                                       // This is only for the .Net 8 migration: MigrationPlugin.InitializeInfVersionFromMaster
                                       // is what turns a legacy MinVersion into this InfVersion (see the "ckli maintenance
                                       // migrate net8" step of the S0 scenario tests). It becomes removable when the Net8
                                       // migration goes away - which requires changing the S0 test.
                                       e.SetAttributeValue( "MinVersion", null );
                                   } );
    }

    /// <summary>
    /// Gets The World's configured packages version bounds from this
    /// <code>
    /// &lt;Packages&gt;
    ///     &lt;Package Name = "..." Version="..." /&gt;
    ///     &lt;Package Name = "Prefix.*" Version="..." /&gt;
    ///  &lt;/Packages&gt;
    /// </code>
    /// VersionTag plugin configuration content.
    /// <para>
    /// The <c>Version</c> is a <see cref="SVersionBound"/>, not a single version: it is the range of versions
    /// the World accepts for that package. A bare "3.2.1" is the floor ">= 3.2.1, no CI version", "3.2.1[Lock]"
    /// is the exact 3.2.1 (a true pin) and "3.2.1[LockMajor]" accepts any 3.x. Every external dependency of the
    /// World must be in its bound: "ckli deps update" brings the ones that are not back to the <see cref="SVersionBound.Base"/>
    /// and never moves one out of its bound.
    /// </para>
    /// <para>
    /// In the <c>Name</c>, each <c>'*'</c> stands for any sequence of characters: "Microsoft.AspNetCore.*"
    /// covers a prefix family, "*.Abstractions" a suffix one and "CK.*.Engine" everything in between - one
    /// line instead of one per identifier, which is what a family that must move together needs. A name
    /// without any <c>'*'</c> is one exact identifier. <b>The first <c>&lt;Package&gt;</c> that matches
    /// wins</b> (see <see cref="PackageBounds"/>), so the declaration order is the priority and an exception
    /// is declared before the family it excepts. A name made only of <c>'*'</c> is a configuration error - a
    /// bound carries a base version, so it applies to a family and not to every external package of the
    /// World - and so are two consecutive <c>'*'</c>, which are always a typo since one already matches
    /// anything.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>The World's configured packages bounds or null on configuration error.</returns>
    public PackageBounds? GetPackagesConfiguration( IActivityMonitor monitor )
    {
        if( _externalPackages != null ) return _externalPackages;
        // The rules are kept in document order: that order is their priority (first match wins).
        var rules = new List<(string Name, SVersionBound Bound)>();
        var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
        bool success = true;
        foreach( var e in PrimaryPluginContext.Configuration.XElement.Elements( "Packages" ).Elements( "Package" ) )
        {
            var name = (string?)e.Attribute( XNames.Name );
            if( string.IsNullOrWhiteSpace( name ) )
            {
                monitor.Error( $"Missing or empty Name attribute on {e}." );
                success = false;
                continue;
            }
            // Each '*' of a Name matches any sequence of characters: the name bounds the whole family it
            // describes. Two refusals only - see the Rule constructor, which enforces the same two.
            if( name.Contains( "**", StringComparison.Ordinal ) )
            {
                monitor.Error( $"Invalid Name attribute of {e}: two consecutive '*' are always a typo, one already matches any sequence of characters." );
                success = false;
                continue;
            }
            if( name.Trim( '*' ).Length == 0 )
            {
                monitor.Error( $"Invalid Name attribute of {e}: a name made only of '*' is not a valid pattern. A bound carries a base version: it applies to a package family, not to every external package of the World." );
                success = false;
                continue;
            }
            var version = (string?)e.Attribute( XNames.Version );
            if( !SVersionBound.TryParse( version, out var bound ) )
            {
                monitor.Error( $"""
                    Unable to parse the Version attribute of {e} as a version bound.
                    Expecting a base version optionally followed by its restrictions: "3.2.1", "3.2.1[Lock]",
                    "3.2.1[LockMajor]", "3.2.1[LockMinor,Stable]" or "3.2.1[AllowCI]".
                    """ );
                success = false;
                continue;
            }
            // A bound that rejects its own base accepts nothing that anyone can name: it would silently
            // block every version of the package instead of constraining them.
            if( !bound.Satisfy( bound.Base ) )
            {
                monitor.Error( $"Invalid Version attribute of {e}: the bound '{bound}' excludes its own base version '{bound.Base}'." );
                success = false;
                continue;
            }
            // The second of two identical names could never match anything: this is a mistake, not a priority.
            if( !names.Add( name ) )
            {
                monitor.Error( $"Duplicate <Package Name=\"{name}\" /> in the <Packages> element." );
                success = false;
                continue;
            }
            rules.Add( (name, bound) );
        }
        if( !success )
        {
            monitor.Error( $"""
                Unable to read <Packages> element from <VersionTag> configuration.
                Expecting:
                <Packages>
                    <Package Name="..." Version="..." />
                    <Package Name="Prefix.*" Version="..." />
                </Packages>
                Configuration is:
                {PrimaryPluginContext.Configuration.XElement}
                """ );
            return null;
        }
        var bounds = new PackageBounds( rules );
        // The order being the priority, a rule declared after one that covers it can never match. That is
        // always a mistake - most often a family declared before its own exception - but not a fatal one:
        // the configuration still says something coherent, so this is a warning and the command goes on.
        for( int i = 1; i < bounds.Rules.Length; ++i )
        {
            for( int j = 0; j < i; ++j )
            {
                if( bounds.Rules[j].Covers( bounds.Rules[i] ) )
                {
                    monitor.Warn( $"""
                        <Package Name=\"{bounds.Rules[i].Name}\" /> can never match: <Package Name=\"{bounds.Rules[j].Name}\" /> is
                        declared before it and already covers it. The first <Package> that matches wins, so an
                        exception must be declared before the family it excepts.
                        """ );
                    break;
                }
            }
        }
        return _externalPackages = bounds;
    }


    /// <summary>
    /// Destroys a "building/" or a "local/" released version. The version tag is deleted, any artifacts are removed.
    /// <para>
    /// This is idempotent (if the "building/" or "local/" version tag doesn't exist, nothing is done) and doesn't trigger the initialization
    /// of the <see cref="VersionTagInfo"/> for the Repo, but if it <see cref="RepoPluginBase{T}.HasRepoInfoBeenCreated(Repo)">has been created</see>
    /// the existing <see cref="TagCommit"/> is removed.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="repo">The source repository.</param>
    /// <param name="version">
    /// The release to destroy.
    /// <see cref="SVersion.IsCSVersion"/> must be true and <see cref="SVersion.BuildMetaData"/> must be empty.
    /// </param>
    /// <param name="removeFromNuGetGlobalCache">
    /// False to let the package in the NuGet global cache (if it exists).
    /// The global cache is "%userprofile%\.nuget\packages" on windows and "~/.nuget/packages" on Mac/Linux.
    /// </param>
    /// <returns>
    /// True on success, false on error: the <paramref name="version"/> is +fake or +deprecated one, or
    /// the assets cannot be properly deleted.
    /// </returns>
    public bool DestroyLocalRelease( IActivityMonitor monitor, Repo repo, SVersion version, bool removeFromNuGetGlobalCache = true )
    {
        Throw.CheckArgument( version.IsCSVersion && version.BuildMetaData.Length == 0 );

        Tag? tag = null;
        BuildContentInfo? tagContent = null;
        if( HasRepoInfoBeenCreated( repo ) )
        {
            return Get( monitor, repo ).DestroyLocalRelease( monitor, version, removeFromNuGetGlobalCache );
        }
        var tagName = $"refs/tags/building/v{version}";
        tag = repo.GitRepository.Repository.Tags[tagName];
        if( tag ==null )
        {
            tagName = $"refs/tags/local/v{version}";
            tag = repo.GitRepository.Repository.Tags[tagName];
        }
        if( tag == null )
        {
            monitor.Trace( $"Tag '{tagName}' already deleted. Skipped DestroyLocalRelease." );
            return true;
        }
        var message = tag.Annotation?.Message;
        if( !BuildContentInfo.TryParse( message, out tagContent ) )
        {
            monitor.Error( $"""
                DestroyLocalRelease failed, unable to parse '{tag.FriendlyName}' content:
                {message}
                """ );
            return false;
        }
        return DoDestroyLocalRelease( monitor, repo, tag, version, tagContent, removeFromNuGetGlobalCache );
    }

    internal bool DoDestroyLocalRelease( IActivityMonitor monitor,
                                         Repo repo,
                                         Tag tag,
                                         SVersion version,
                                         BuildContentInfo tagContent,
                                         bool removeFromNuGetGlobalCache )
    {
        // Ignore errors: we try to remove everything we can.
        repo.GitRepository.DeleteLocalTags( monitor, [tag.CanonicalName] );
        return _artifactHandlerPlugin.DestroyLocalRelease( monitor, repo, version, tagContent, removeFromNuGetGlobalCache );
    }

    // A "+fake" that none of the root branches ("stable", "dev/stable" and their "origin/" remote branches)
    // contains is a branch fake (see TagCommit.IsBranchFake). When no root branch exists at all (the very
    // first version is not yet created), every fake is a root one.
    List<TagCommit>? ClassifyBranchFakes( Repository r, List<TagCommit> validTags )
    {
        List<TagCommit>? result = null;
        List<Commit>? rootTips = null;
        foreach( var tc in validTags )
        {
            if( !tc.IsFakeVersion ) continue;
            rootTips ??= GetRootTips( r );
            if( rootTips.Count == 0 ) return null;
            if( !rootTips.Any( tip => VersionTagInfo.IsAncestorOrSelf( r, tc.Commit, tip ) ) )
            {
                tc.SetBranchFake();
                result ??= new List<TagCommit>();
                result.Add( tc );
            }
        }
        return result;
    }

    // The tips of the root branches: "stable", "dev/stable" and their "origin/" remote branches.
    List<Commit> GetRootTips( Repository r )
    {
        var root = _branchModel.BranchNamespace.Root;
        var tips = new List<Commit>();
        foreach( var name in new[] { root.Name, root.DevName, $"origin/{root.Name}", $"origin/{root.DevName}" } )
        {
            var tip = r.Branches[name]?.Tip;
            if( tip != null ) tips.Add( tip );
        }
        return tips;
    }

    // Whether one of the root branches (see GetRootTips) contains the commit.
    bool IsInRootBranch( Repository r, Commit c ) => GetRootTips( r ).Any( tip => VersionTagInfo.IsAncestorOrSelf( r, c, tip ) );

    (SVersion? Inf, SVersion? Sup) ReadRepoConfiguration( IActivityMonitor monitor, Repo repo )
    {
        var config = PrimaryPluginContext.GetConfigurationFor( repo );
        SVersion? inf = ReadVersionAttribute( monitor, config, XNames.InfVersion );

        SVersion? sup = ReadVersionAttribute( monitor, config, XNames.SupVersion );
        if( World.Name.IsDefaultWorld )
        {
            if( sup != null )
            {
                monitor.Warn( $"""
                    In a default World (not a LTS one), there must be no SupVersion.
                    Removing VersionTagPlugin.SupVersion = "{sup}" for '{repo}'.
                    """ );
                config.Edit( monitor, ( monitor, e ) => e.Attribute( XNames.SupVersion )!.Remove() );
            }
        }
        else
        {
            // LTS world: the sup version must exist. That should be fixed by the user.
            sup = ReadVersionAttribute( monitor, config, XNames.SupVersion );
            if( inf >= sup )
            {
                monitor.Warn( $"Invalid Inf/SupVersion range in '{repo}'. In a LTS World, the SupVersion must exist and be greater than InfVersion. This must be manually fixed." );
            }
        }
        return (inf, sup);

        static SVersion? ReadVersionAttribute( IActivityMonitor monitor,
                                               PluginConfiguration config,
                                               XName name )
        {
            Throw.DebugAssert( config.Repo != null );
            var text = config.XElement.Attribute( name )?.Value;
            if( string.IsNullOrWhiteSpace( text ) )
            {
                return null;
            }
            if( !SVersion.TryParse( text, out var v ) )
            {
                monitor.Warn( $"""
                    Invalid '{config.Repo.DisplayPath}' VersionTagPlugin.{name.LocalName}: '{text}'.
                    Considering it missing.
                    """ );
                return null;
            }
            if( !v.IsPrerelease || v.Prerelease != "0" )
            {
                var newV = SVersion.Create( v.Major, v.Minor, v.Patch, "0" );
                monitor.Warn( $"""
                    Fixed '{config.Repo.DisplayPath}', VersionTagPlugin.{name.LocalName}: '{v}' to '{newV}'.
                    Infimum and Supremum must both end with the minimal prerelease marker '-0'.
                    """ );
                v = newV;
                config.Edit( monitor, ( monitor, e ) => e.SetAttributeValue( name.LocalName, v.ToString() ) );
            }
            return v;
        }
    }

    /// <summary>
    /// Creates the <see cref="VersionTagInfo"/> for the Repo.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository to consider.</param>
    /// <returns>The version information for the repository.</returns>
    protected override VersionTagInfo Create( IActivityMonitor monitor, Repo repo )
    {
        var (infVersion, supVersion) = ReadRepoConfiguration( monitor, repo );
        // We initialize the info in two steps because TagCommits need their VersionTagInfo.
        var info = new VersionTagInfo( this, repo, infVersion, supVersion );

        var isExecutingIssue = PrimaryPluginContext.Command is CKliIssue;
        var r = repo.GitRepository.Repository;

        // Collects +invalid tags during the first pass. Subsequent passes ignores any version tags
        // that appears in this map.
        Dictionary<SVersion, (SVersion V, Tag T)>? invalidTags = null;
        // Collects conflicting tags.
        List<((SVersion V, Tag T) T1, (SVersion V, Tag T) T2, TagConflict C)>? tagConflicts = null;
        // Collects tags that are ignored and can be locally removed (typically because they have
        // a corresponding invalidTags).
        List<Tag>? removableTags = null;
        // +deprecated tags that are lightweight or have a non parsable DeprecatedTagInfo. 
        List<(SVersion V, Tag T)>? badDeprecatedTags = null;
        // Regular tags (non +fake nor +deprecated) that are lightweight or have a non parsable BuildContentInfo.
        List<(SVersion V, Tag T)>? lightweightOrUnreadableRegularTags = null;
        // Collects the tags that are "ci.0" or "--ci.0". They are not directly TagCommits but associated
        // to their primary, non-CI TagCommit.
        List<(SVersion V, Tag T)>? ci0VersionTags = null;
        // The "--ci.0+deprecated" tags: the deprecation of a release whose only published name is its "--ci.0" (its
        // base is a "+fake"). They are attached to their base TagCommit.
        List<(SVersion V, Tag T, DeprecatedTagInfo D)>? ci0DeprecatedTags = null;
        // The potentially valid TagCommit that will be processed by subsequent passes to be added to
        // the v2c dictionary.
        // This validTags list is temporary (first pass) to build the v2c index.
        List<TagCommit> validTags = new List<TagCommit>();

        // First pass: filters out non conformant tags (warns), versions outside Inf/SupVersion (ignore),
        // non parsable regular and +deprecated and collect +invalid and ci0 version and tags.
        FirstTagCollect( monitor,
                         info,
                         r,
                         validTags,
                         ref removableTags,
                         ref tagConflicts,
                         ref invalidTags,
                         ref badDeprecatedTags,
                         ref lightweightOrUnreadableRegularTags,
                         ref ci0VersionTags,
                         ref ci0DeprecatedTags );

        // The "+fake" that the root branch doesn't contain are branch fakes: they are excluded from the
        // topHot/lastStable election below, they are the base of the TagCommitTree that contain them.
        var branchFakes = ClassifyBranchFakes( r, validTags );

        // Applies +invalid tags to badDeprecatedTags and lightweightOrUnreadableRegularTags (for ci0VersionTags
        // this is done below, when processing them).
        if( badDeprecatedTags != null && invalidTags != null )
        {
            for( int i = 0; i < badDeprecatedTags.Count; ++i )
            {
                var (v, t) = badDeprecatedTags[i];
                if( ApplyInvalid( invalidTags, ref tagConflicts, ref removableTags, v, t ) )
                {
                    badDeprecatedTags.RemoveAt( i-- );
                }
            }
        }

        if( lightweightOrUnreadableRegularTags != null && invalidTags != null )
        {
            for( int i = 0; i < lightweightOrUnreadableRegularTags.Count; ++i )
            {
                var (v, t) = lightweightOrUnreadableRegularTags[i];
                if( ApplyInvalid( invalidTags, ref tagConflicts, ref removableTags, v, t ) )
                {
                    lightweightOrUnreadableRegularTags.RemoveAt( i-- );
                }
            }
        }

        // Second pass: filters out the invalid tags and produces the v2C index
        //              along with potential tag conflicts.
        //              During this pass, we also compute the topHot (that is the greatest version tag)
        //              and the lastStable (that can be seen as the "baseHot").
        var v2c = new Dictionary<SVersion, TagCommit>();
        TagCommit? topHot = null;
        TagCommit? lastStable = null;
        foreach( var newOne in validTags )
        {
            // This filters out any version tags (regular, +fake or +deprecated): +invalid always wins.
            if( invalidTags != null && ApplyInvalid( invalidTags, ref tagConflicts, ref removableTags, newOne.Version, newOne.Tag ) )
            {
                continue;
            }

            // The newOne tag is not "removed" by an associated "+invalid".
            // If newOne version has not been discovered yet, it is easy: register the SVersion -> TagCommit in v2C dictionary.
            // Otherwise, it is a little bit subtler :-).
            if( v2c.TryGetValue( newOne.Version, out var exists ) )
            {
                Throw.DebugAssert( topHot != null );
                // If the version is on different commits, this is a tag conflict... except if one of the tag is a "+fake" and the other one
                // is the regular version or a "+deprecated" one: this is a "+fake" tag that has eventually been generated (and potentially deprecated).
                //
                // The fake tag can be removed if the regular version has been published (otherwise we keep it in order for the user to be
                // able to delete the "local/" generated version without losing the "+fake"). This also applies to deprecation: a "+deprecated"
                // is necessarily published.
                //
                if( newOne.IsFakeVersion )
                {
                    if( exists.IsFakeVersion )
                    {
                        tagConflicts ??= new();
                        tagConflicts.Add( ((exists.Version, exists.Tag), (newOne.Version, newOne.Tag), TagConflict.DuplicatedVersionTag) );
                        continue;
                    }
                    // Easy (we ignore - but remember - the fake newOne or remove it if the regular or deprecated tag is published):
                    // A branch fake is never attached: only the root branch produces stable versions, a "local/" of
                    // the same version can only come from a root fake.
                    if( exists.IsBuildingOrLocal && !newOne.IsBranchFake )
                    {
                        // The fake version has been built, but not published.
                        // We must keep the +fake until the version is published but we CANNOT do this:
                        //
                        // v2c.Add( newOne.Version, newOne );
                        //
                        // The version is the v2c key (this will throw: one version => one TagCommit), so:
                        // - Like the CI0Version, we have a "TagCommit? FakeVersion { get; }" on TagCommit.
                        // - The "local/" one holds the FakeVersion.
                        Throw.DebugAssert( "A +fake is always published and stable.", newOne.Version.IsStable && !newOne.IsBuildingOrLocal );
                        // Same version: the fake is attached whatever the commits are. The fake was set on a
                        // commit and this version has been built there or on a descendant (the initial version
                        // bootstrap does exactly this), and the link is what makes exists eligible as lastStable.
                        Throw.DebugAssert( exists.IsOrHasFakeVersion is false );
                        exists.SetFake( newOne );
                        Throw.DebugAssert( exists.IsOrHasFakeVersion is true );
                        // exists can now be the lastStable because IsOrHasFakeVersion is now true!
                        if( lastStable == null || lastStable.Version < exists.Version )
                        {
                            lastStable = exists;
                        }
                    }
                    else if( !exists.IsBuildingOrLocal )
                    {
                        // The fake version has been published, we don't really need the +fake anymore.
                        if( _removeUselessFakeTag )
                        {
                            removableTags ??= new List<Tag>();
                            removableTags.Add( newOne.Tag );
                        }
                    }
                    // The lastStable and the topHot stays where they are (they must be on the exists rather than the +fake),
                    continue;
                }
                if( exists.IsFakeVersion )
                {
                    if( newOne.IsFakeVersion )
                    {
                        tagConflicts ??= new();
                        tagConflicts.Add( ((exists.Version, exists.Tag), (newOne.Version, newOne.Tag), TagConflict.DuplicatedVersionTag) );
                        continue;
                    }
                    // The collected fake tag is replaced with the new regular or deprecated one.
                    v2c[exists.Version] = newOne;
                    // Same as above:
                    //  - If newOne is published, we can remove the +fake one.
                    //  - Otherwise we associate the existing +fake to the "local/" newOne.
                    if( newOne.IsBuildingOrLocal )
                    {
                        // Same version: attached whatever the commits are (see SetFake).
                        // A branch fake is never attached (see above).
                        if( !exists.IsBranchFake ) newOne.SetFake( exists );
                    }
                    else if( _removeUselessFakeTag )
                    {
                        removableTags ??= new List<Tag>();
                        removableTags.Add( exists.Tag );
                    }
                    // The lastStable becomes the "local/" with the associated FakeVersion and the topHot
                    // prefers the actual "local/" to the "+fake".
                    ReplaceTagCommit( ref topHot, ref lastStable, exists, newOne );
                    continue;
                }
                // Now that "+fake" vs. ("regular" or "deprecated") have been handled, if the same version appears on different commits,
                // this is a (severe) conflict.
                if( newOne.Commit.Sha != exists.Sha )
                {
                    tagConflicts ??= new();
                    tagConflicts.Add( ((exists.Version, exists.Tag), (newOne.Version, newOne.Tag), TagConflict.SameVersionOnDifferentCommit) );
                    continue;
                }
                // The +fake have been handled on both sides.
                // The commit is tagged with 2 identical versions. What differs is the +deprecated, and/or "local/" prefix.
                // "local/" applies to regular (deprecations are published) but we can ignore this here: if a "local/" duplicates
                // a non "local/" (with the same build metadata), we consider that the non local wins.
                bool existsIsDeprecatedTag = exists.Version.HasDeprecatedMetadata;
                bool newOneIsDeprecatedTag = newOne.Version.HasDeprecatedMetadata;
                if( existsIsDeprecatedTag == newOneIsDeprecatedTag && exists.IsBuildingOrLocal != newOne.IsBuildingOrLocal )
                {
                    if( newOne.IsBuildingOrLocal )
                    {
                        removableTags ??= new List<Tag>();
                        removableTags.Add( newOne.Tag );
                    }
                    else
                    {
                        removableTags ??= new List<Tag>();
                        removableTags.Add( exists.Tag );
                        v2c[newOne.Version] = newOne;
                        // The published newOne takes over from the "local/" exists.
                        ReplaceTagCommit( ref topHot, ref lastStable, exists, newOne );
                    }
                    continue;
                }
                // Here, we can handle "valid" (expected) conflict between a deprecated and regular version.
                //
                // Because we previously excluded bad +deprecated tags (with unreadable content), we can keep the
                // code simple here.
                //
                // A partially deprecated release stays a regular one for the packages that are not deprecated:
                // the regular tag is collected and carries the deprecation.
                if( existsIsDeprecatedTag != newOneIsDeprecatedTag
                    && !exists.IsBuildingOrLocal && !newOne.IsBuildingOrLocal
                    && !(existsIsDeprecatedTag ? exists : newOne).IsDeprecatedVersion )
                {
                    var (regular, deprecated) = existsIsDeprecatedTag ? (newOne, exists) : (exists, newOne);
                    regular.AttachPartialDeprecation( deprecated );
                    if( regular == newOne )
                    {
                        v2c[newOne.Version] = newOne;
                        ReplaceTagCommit( ref topHot, ref lastStable, exists, newOne );
                    }
                    continue;
                }
                if( exists.IsDeprecatedVersion && newOne.IsRegularVersion )
                {
                    // The collected tag is the deprecated one.
                    // We have nothing to do except that the regular version can be deleted IIF the deprecation expired.
                    if( exists.DeprecatedInfo.HasExpired )
                    {
                        removableTags ??= new List<Tag>();
                        removableTags.Add( newOne.Tag );
                    }
                    Throw.DebugAssert( "The topHot and lastStable cannot be the newOne (but they may be the 'exists' one).", topHot != newOne && lastStable != newOne );
                    continue;
                }
                if( newOne.IsDeprecatedVersion && exists.IsRegularVersion )
                {
                    // The collected tag is replaced with the deprecated one.
                    // The regular tag can be removed.
                    v2c[newOne.Version] = newOne;
                    if( newOne.DeprecatedInfo.HasExpired )
                    {
                        removableTags ??= new List<Tag>();
                        removableTags.Add( exists.Tag );
                    }
                    // topHot may become deprecated.
                    // If no better topHot pops, this is annoying (see below).
                    ReplaceTagCommit( ref topHot, ref lastStable, exists, newOne );
                    continue;
                }
                // 2 regular tags: we must be able to chose a best one or this is
                // a DuplicatedVersionTag tag conflict.
                // Note: This "best resolution" is questionable. At the start of the CKli project this seemed
                //       important but now this seems... less obvious.
                if( exists.IsRegularVersion && newOne.IsRegularVersion )
                {
                    // If both versions are regular, we try to resolve the conflict by choosing
                    // - an annotated tag with a parsable content info
                    // - over an annotated tag with invalid content info
                    // - over a lightweight tag.
                    // - On "equality", a tag that starts with 'v' over a tag without 'v' prefix.
                    var best = ResolveConflict( v2c, exists, newOne, ref removableTags );
                    if( best != null )
                    {
                        if( best == newOne ) ReplaceTagCommit( ref topHot, ref lastStable, exists, newOne );
                        continue;
                    }
                }
                // No luck: this definitely is a conflict.
                tagConflicts ??= new();
                tagConflicts.Add( ((exists.Version, exists.Tag), (newOne.Version, newOne.Tag), TagConflict.DuplicatedVersionTag) );
            }
            else
            {
                TrackTagCommit( ref topHot, ref lastStable, newOne );
                v2c.Add( newOne.Version, newOne );
            }
        }
#if DEBUG
        // validTags must not be used anymore: v2c contains the final valid TagCommit.
        validTags = null!;
#endif

        // Third pass: index the TagCommit by their commit's sha.
        // Up to here the tags have only been checked "by version". A commit produces at most ONE version,
        // so two version tags on one commit is a TagConflict.MultipleVersionsOnSameCommit... except when one
        // of them is a "+fake" that the other version is legitimately based on.
        //
        // A "+fake" declares "consider this version released here". Another version tag on that same commit
        // is then acceptable exactly when the build would have accepted it, i.e. when the fake is
        // SameStableAs the other version (same Major.Minor.Patch, so a prerelease or CI version of the very
        // version the fake declares) - the very test TagCommit.CanBearVersion applies. Anything else is
        // nonsense in both directions:
        //  - if a released version exists, a "+fake" for an unrelated future version belongs on one of that
        //    commit's PARENTS, not on it;
        //  - if the "+fake" exists, that commit cannot have produced a version unrelated to it.
        //
        // Note that the equal-version case ('v4.3.2+fake' and the built 'local/v4.3.2') never reaches this
        // pass at all: they share the v2c key, so the fake was shadowed and attached as TagCommit.FakeVersion
        // by the "by version" pass above.
        //
        // This runs before the HotZoneInfo is created and before the "ci.0" tags are processed: those only
        // ever add an existing TagCommit instance under another version key, always on the same commit, so
        // they cannot change this index.
        var sha2c = new Dictionary<string, TagCommit>( v2c.Count );
        foreach( var tc in v2c.Values )
        {
            if( !sha2c.TryGetValue( tc.Sha, out var onSameCommit ) )
            {
                sha2c.Add( tc.Sha, tc );
                continue;
            }
            // A TagCommit that holds a "ci.0" version appears twice in v2c (under its own version and
            // under the ci.0 one): same instance, nothing to do.
            if( onSameCommit == tc ) continue;

            // Exactly one of them must be the "+fake", and it must be SameStableAs the other one.
            // The fake keeps its own v2c entry (its version differs) so it stays reachable by version and
            // can be the lastStable: there is nothing to attach here, only the produced version to index.
            TagCommit? fake = null;
            TagCommit? produced = null;
            if( onSameCommit.IsFakeVersion != tc.IsFakeVersion )
            {
                fake = onSameCommit.IsFakeVersion ? onSameCommit : tc;
                produced = onSameCommit.IsFakeVersion ? tc : onSameCommit;
            }
            if( fake != null && fake.Version.SameStableAs( produced!.Version ) )
            {
                sha2c[tc.Sha] = produced;
                continue;
            }
            // Order the pair by version so the reported issue is stable across runs
            // (v2c.Values enumeration order is not specified).
            var (t1, t2) = onSameCommit.Version < tc.Version ? (onSameCommit, tc) : (tc, onSameCommit);
            tagConflicts ??= new();
            tagConflicts.Add( ((t1.Version, t1.Tag), (t2.Version, t2.Tag), TagConflict.MultipleVersionsOnSameCommit) );
        }

        // The branch fakes that survived the passes (+invalid, conflicts): the ones that are the v2c entry of their version.
        IReadOnlyList<TagCommit> finalBranchFakes = branchFakes == null
                                                        ? []
                                                        : branchFakes.Where( f => ReferenceEquals( v2c.GetValueOrDefault( f.Version ), f ) ).ToList();

        // topHot can be +deprecated... The correct workflow should be to deprecate a version after having produced at least one next version.
        // If this happens, we can:
        // - Restore the regular tag:
        //   - If it appears in the removableTags, by removing it (easy).
        //   - otherwise, recreating it from the content info in the deprecated tag.
        // - Do nothing (current choice): the state of the system is not really good...

        // Two HotZone issues: no version tags (Build plugin can auto fix that) and a top hot that is "too much higher" than the last
        // stable (this is a strong signal of a bad tag that should be deleted).
        VersionTagInfo.HotZoneInfo? hotZone = null;
        if( lastStable == null )
        {
            if( !isExecutingIssue )
            {
                // No hot zone.
                // The build plugin will handle this.
                monitor.Warn( $"No initial version found in '{repo.DisplayPath}'." );
            }
        }
        else
        {
            Throw.DebugAssert( topHot != null );
            // The HotZoneInfo will create the required manual fix if topHot.Version > (lastStable.Major + 1, 0, 0)
            // (or equal to it without being an unpublished "building/" or "local/" release) or (when lastStable is a +fake or is a "local/" with an associated FakeVersion) if topHot is greater
            // to the fake version (a fake version is always stable).
            hotZone = VersionTagInfo.HotZoneInfo.Create( monitor, info, lastStable, topHot, finalBranchFakes );
        }

        // Time to work on the "ci.0" version tags.
        if( ci0VersionTags != null )
        {
            for( int i = 0; i < ci0VersionTags.Count; ++i )
            {
                (SVersion? v, Tag? t) = ci0VersionTags[i];
                Throw.DebugAssert( v.CINumber == 0 );
                if( invalidTags != null && ApplyInvalid( invalidTags, ref tagConflicts, ref removableTags, v, t ) )
                {
                    ci0VersionTags.RemoveAt( i-- );
                    continue;
                }
                // --ci.0 can be on the +fake with the same Major.Minor.Patch (or on the version that has since
                // replaced this +fake on the same commit: the +fake has been built or published)
                // or on a non fake with a previous patch number.
                var vBase = v.SetCINumber( -1, impactStablePatchNumber: false );
                if( (!v2c.TryGetValue( vBase, out var tBase ) || !(tBase.IsFakeVersion || tBase.Sha == t.Target.Sha)) && v.Patch > 0 )
                {
                    vBase = v.SetCINumber( -1, impactStablePatchNumber: true );
                    if( v2c.TryGetValue( vBase, out tBase ) && tBase.IsFakeVersion ) 
                    {
                        tBase = null;
                    }
                }
                // If we cannot find the base commit, we may emit an issue... But since this is --ci.0 versions
                // that are rather special (and should be rare), we prefer forget this tag: we add it to the removables.
                if( tBase == null )
                {
                    removableTags ??= new List<Tag>();
                    removableTags.Add( t );
                }
                else
                {
                    // The basic definition of a --ci.0 is to be on the exact same commit as its base!
                    if( tBase.Commit.Sha != t.Target.Sha )
                    {
                        tagConflicts ??= new List<((SVersion V, Tag T) T1, (SVersion V, Tag T) T2, TagConflict C)>();
                        tagConflicts.Add( ((v, t), (tBase.Version, tBase.Tag), TagConflict.CI0VersionOnOtherCommit) );
                    }
                    else
                    {
                        // Associate the --ci.0 tag to its base.
                        if( tBase.CI0VersionTag != null )
                        {
                            Throw.DebugAssert( "non null tag => version is not null.", tBase.CI0Version != null );
                            // The 2 tags can only differ by their "local/" prefix.
                            // We keep the published, and add the "local/" to the removable tags.
                            Throw.DebugAssert( tBase.CI0Version.IsBuildingOrLocal() != v.IsBuildingOrLocal() );
                            removableTags ??= new List<Tag>();
                            if( tBase.CI0Version.IsBuildingOrLocal() )
                            {
                                removableTags.Add( tBase.CI0VersionTag );
                                tBase.SetCI0VersionTag( t, v );
                                v2c[v] = tBase;
                            }
                            else
                            {
                                removableTags.Add( t );
                            }
                        }
                        else
                        {
                            tBase.SetCI0VersionTag( t, v );
                            v2c.Add( v, tBase );
                        }
                    }
                }
            }
        }
        if( ci0DeprecatedTags != null )
        {
            foreach( var (v, t, d) in ci0DeprecatedTags )
            {
                // Same base as the "--ci.0" tag (that may have been removed: the release is dead). A "+deprecated"
                // tag memorizes a published version: it is never removable, an orphan one is only ignored.
                var ci0 = v.SetBuildMetaData( null );
                if( !(v2c.TryGetValue( ci0, out var tBase ) && tBase.Sha == t.Target.Sha)
                    && !(v2c.TryGetValue( ci0.SetCINumber( -1, impactStablePatchNumber: false ), out tBase ) && tBase.Sha == t.Target.Sha)
                    && !(ci0.Patch > 0 && v2c.TryGetValue( ci0.SetCINumber( -1, impactStablePatchNumber: true ), out tBase ) && tBase.Sha == t.Target.Sha) )
                {
                    monitor.Warn( $"Ignoring '{t.FriendlyName}' in '{repo.DisplayPath}': no version tag on its commit is its base." );
                    continue;
                }
                tBase.AttachCI0Deprecation( t, ci0, d );
            }
        }


        if( !isExecutingIssue )
        {
            if( tagConflicts != null )
            {
                monitor.Warn( $"{tagConflicts.Count} tag conflicts in repository '{repo.DisplayPath}'. Use 'ckli issue' for details." );
            }
            else if( lightweightOrUnreadableRegularTags != null )
            {
                monitor.Warn( $"At least one version tag issue in '{repo.DisplayPath}'. Use 'ckli issue' for details." );
            }
            else if( _autoFixRemovableTag && removableTags != null )
            {
                // On error, let the error be logged but don't throw (or should we throw?).
                using( monitor.OpenInfo( $"AutoFixRemovableTag: removing {removableTags.Count} tags." ) )
                {
                    repo.GitRepository.DeleteLocalTags( monitor, removableTags.Select( t => t.CanonicalName ) );
                }
            }
        }

        info.Initialize( hotZone,
                         v2c,
                         sha2c,
                         finalBranchFakes,
                         removableTags,
                         invalidTags,
                         tagConflicts,
                         badDeprecatedTags,
                         lightweightOrUnreadableRegularTags );
        return info;

        static TagCommit? ResolveConflict( Dictionary<SVersion, TagCommit> v2c, TagCommit exists, TagCommit newOne, ref List<Tag>? removableTags )
        {
            Throw.DebugAssert( newOne.Sha == exists.Sha );
            // Annotated is better than lightweight, if both are annotated,
            // a parsable content info is better.
            var bestOnAnnotation = newOne.Tag.IsAnnotated
                                    ? (exists.Tag.IsAnnotated
                                        ? (newOne.BuildContentInfo != null
                                            ? (exists.BuildContentInfo != null
                                                ? null
                                                : newOne)
                                            : (exists.BuildContentInfo == null
                                                ? null
                                                : exists))
                                        : newOne)
                                    : (exists.Tag.IsAnnotated
                                        ? exists
                                        : null);
            // No better one: use the 'v' prefix.
            var best = bestOnAnnotation ?? (newOne.Version.ParsedText![0] == 'v'
                                            ? (exists.Version.ParsedText![0] == 'v'
                                                ? null
                                                : newOne)
                                            : (exists.Version.ParsedText![0] == 'v'
                                                ? exists
                                                : null));
            // No one is better: BuildMetaData difference.
            // Gives up.
            if( best != null )
            {
                removableTags ??= new List<Tag>();
                if( best != exists )
                {
                    v2c[best.Version] = best;
                    removableTags.Add( exists.Tag );
                }
                else
                {
                    removableTags.Add( newOne.Tag );
                }
            }
            return best;
        }

        static void FirstTagCollect( IActivityMonitor monitor,
                                     VersionTagInfo info,
                                     Repository r,
                                     List<TagCommit> validTags,
                                     ref List<Tag>? removableTags,
                                     ref List<((SVersion V, Tag T) T1, (SVersion V, Tag T) T2, TagConflict C)>? tagConflicts,
                                     ref Dictionary<SVersion, (SVersion V, Tag T)>? invalidTags,
                                     ref List<(SVersion V, Tag T)>? badDeprecatedTags,
                                     ref List<(SVersion V, Tag T)>? lightweightOrUnreadableRegularTags,
                                     ref List<(SVersion V, Tag T)>? ci0VersionTags,
                                     ref List<(SVersion V, Tag T, DeprecatedTagInfo D)>? ci0DeprecatedTags )
        {
            bool hasBadTagNames = false;
            List<string>? nonConformantTags = null;
            List<string>? invalidParsedPrefixTags = null;
            foreach( var t in r.Tags )
            {
                var tagName = t.FriendlyName;
                if( !GitRepository.IsCKliValidTagName( tagName ) )
                {
                    hasBadTagNames = true;
                    continue;
                }
                // Consider only target that is a commit (safe cast).
                if( t.Target is not Commit c )
                {
                    continue;
                }
                var v = SVersion.ParseNoThrow( tagName, allowPrefix: true );
                // If the tag doesn't look like a version, ignore it.
                // And if it is valid but above or equal to SupVersion or below or equal to InfVersion: ignore.
                if( !v.IsValid
                    || (info.SupVersion != null && v >= info.SupVersion) || v <= info.InfVersion )
                {
                    continue;
                }
                // The tag is a valid SVersion and in the ]Inf,Sup[ range.
                // Consider only tag that are Conformant SVersion and a empty or "local/" ParsedPrefix.
                // a "local/" version cannot be a +fake, +deprecated nor +invalid: a "local/" is a regular version.
                bool invalidParsedPrefix = false;
                bool invalidBuildingOrLocalPrefix = false;
                bool invalidNonStableFake = false;
                if( v.VersionKind == CSVersionKind.None
                    || (invalidParsedPrefix = (!string.IsNullOrEmpty( v.ParsedPrefix ) && v.ParsedPrefix != "building/" && v.ParsedPrefix != "local/"))
                    || (invalidBuildingOrLocalPrefix = (v.HasFakeMetadata || v.HasDeprecatedMetadata || v.HasInvalidMetadata) && v.IsBuildingOrLocal() )
                    // A +fake declares a stable version to be produced here: it cannot be a prerelease.
                    // The whole "+fake" handling relies on this (the fake is the base of the hot zone and
                    // the version the build produces), so it is filtered out here once rather than
                    // defended against at every use site.
                    || (invalidNonStableFake = (v.HasFakeMetadata && !v.IsStable)) )
                {
                    if( invalidBuildingOrLocalPrefix )
                    {
                        nonConformantTags ??= [];
                        nonConformantTags.Add( $"Invalid 'building/' or local/' prefix: +fake, +deprecated or +invalid tags must not be local. ({tagName})" );
                    }
                    else if( invalidNonStableFake )
                    {
                        nonConformantTags ??= [];
                        nonConformantTags.Add( $"A +fake tag must be a stable version, not a prerelease. ({tagName})" );
                    }
                    else if( invalidParsedPrefix )
                    {
                        invalidParsedPrefixTags ??= [];
                        invalidParsedPrefixTags.Add( tagName );
                    }
                    else
                    {
                        // Reparse to have the error explanation.
                        v = SVersion.ParseNoThrow( tagName, allowPrefix: true, mustBeCSVersion: true );
                        Throw.DebugAssert( !v.IsValid );
                        // The ToString is the "ErrorMessage (ParsedText)".
                        nonConformantTags ??= [];
                        nonConformantTags.Add( v.ToString() );
                    }
                    // Skip this non-conformant version.
                    continue;
                }

                // A +invalid tag totally cancels an existing version tag. We collect them
                // and apply them once all the valid tags have been collected.
                //
                // The +invalid tags are temporary artifacts that are used to distribute the information
                // across the repositories. Once the bad tag doesn't appear anywhere, a +invalid tag 
                // must/can be removed.
                //
                if( v.HasInvalidMetadata )
                {
                    invalidTags ??= new Dictionary<SVersion, (SVersion V, Tag T)>();
                    // If the same version+invalid has been found already, it is an error (DuplicateInvalidTag)
                    if( invalidTags.TryGetValue( v, out var exists ) )
                    {
                        tagConflicts ??= [];
                        tagConflicts.Add( (exists, (v, t), TagConflict.DuplicateInvalidTag) );
                    }
                    else
                    {
                        invalidTags.Add( v, (v, t) );
                    }
                    continue;
                }
                // A +deprecated was a published version. They appear in the VersionTagInfo.TagCommits (like a +fake
                // when no corresponding published or "local/" exist).
                // This is required, for instance, to be able to produce a 4.0.1 fix after the deprecated 4.0.0 version.
                //
                // As opposed to +invalid tags, +deprecated tags should never be deleted. They memorize the
                // existence of a version and contain the BuildContentInfo of the deprecated version: if they
                // cannot be parsed (reason, expiration, build content), we catch them here (these are
                // issues currently exposed as "RemovableTag" issues) to avoid too complex error handling.
                //
                // A CI build version cannot be +fake (the parser rejects it) but it can be +deprecated: it is a
                // published version like any other one.
                //
                DeprecatedTagInfo? deprecatedInfo = null;
                if( v.HasDeprecatedMetadata && !DeprecatedTagInfo.TryParse( t.Annotation?.Message, out deprecatedInfo ) )
                {
                    badDeprecatedTags ??= new List<(SVersion V, Tag T)>();
                    badDeprecatedTags.Add( (v, t) );
                }
                else
                {
                    Throw.DebugAssert( "A CI version has no +fake (+invalid is possible but has been handled above).",
                                       !v.IsCI || !v.HasFakeMetadata );
                    if( v.CINumber == 0 && deprecatedInfo != null )
                    {
                        ci0DeprecatedTags ??= [];
                        ci0DeprecatedTags.Add( (v, t, deprecatedInfo) );
                    }
                    else if( v.CINumber == 0 )
                    {
                        // This list will be processed after all other processes to either:
                        // - Set the HasCI0Version flag on the corresponding TagCommit if it exists and the commit is the same.
                        // - Adds a tagConflict of the non-CI version is defined on another commit than this one.
                        // - Adds this version tag to the removable tags if the corresponding TagCommit cannot be found.
                        ci0VersionTags ??= new List<(SVersion V, Tag T)>();
                        ci0VersionTags.Add( (v, t) );
                    }
                    else
                    {
                        BuildContentInfo? contentInfo = null;
                        if( !v.HasFakeMetadata && deprecatedInfo == null && !BuildContentInfo.TryParse( t.Annotation?.Message, out contentInfo ) )
                        {
                            lightweightOrUnreadableRegularTags ??= [];
                            lightweightOrUnreadableRegularTags.Add( (v, t) );
                        }
                        else
                        {
                            var tc = new TagCommit( info, v, c, t, contentInfo ?? deprecatedInfo?.ContentInfo, deprecatedInfo );
                            validTags.Add( tc );
                        }
                    }
                }
            }
            if( hasBadTagNames )
            {
                monitor.Warn( $"One or more tags have been ignored in '{info.Repo.DisplayPath}'. Use 'ckli tag list' to identify them." );
            }
            if( nonConformantTags != null || invalidParsedPrefixTags != null )
            {
                if( nonConformantTags != null )
                {
                    var sep = Environment.NewLine + "- ";
                    monitor.Info( $"Ignored {nonConformantTags.Count} non Conformant SVersion tags:{sep}{nonConformantTags.Concatenate( sep )}" );
                }
                if( invalidParsedPrefixTags != null )
                {
                    monitor.Info( $"""
                    Ignored {invalidParsedPrefixTags.Count} tags with an unexpected prefix:
                    '{invalidParsedPrefixTags.Concatenate( "', '" )}'.
                    """ );
                }

            }
        }

        static bool ApplyInvalid( Dictionary<SVersion, (SVersion V, Tag T)> invalidTags,
                                  ref List<((SVersion V, Tag T) T1, (SVersion V, Tag T) T2, TagConflict C)>? tagConflicts,
                                  ref List<Tag>? removableTags,
                                  SVersion v,
                                  Tag t )
        {
            if( invalidTags.TryGetValue( v, out var invalid ) )
            {
                if( t.PeeledTarget.Sha != invalid.T.Target.Sha )
                {
                    tagConflicts ??= [];
                    tagConflicts.Add( (invalid, (v, t), TagConflict.InvalidTagOnWrongCommit) );
                }
                else
                {
                    removableTags ??= [];
                    removableTags.Add( t );
                }
                return true;
            }
            return false;
        }

        // Called whenever newOne takes over the v2c entry that exists was holding.
        // Transferring topHot/lastStable by identity is NOT enough: newOne may QUALIFY as lastStable where
        // exists could not. A "local/" TagCommit is only eligible when it carries a FakeVersion (see
        // TrackTagCommit), so when a published tag replaces a "local/" one of the same version, lastStable
        // was left null and the repository reported "No initial version found" although its version was
        // published - the exact state a publication interrupted after the version tag was created leaves
        // behind ("v0.0.0+fake" + "local/v0.0.0" + "v0.0.0").
        static void ReplaceTagCommit( ref TagCommit? topHot, ref TagCommit? lastStable, TagCommit exists, TagCommit newOne )
        {
            if( topHot == exists ) topHot = newOne;
            if( lastStable == exists ) lastStable = newOne;
            TrackTagCommit( ref topHot, ref lastStable, newOne );
        }

        static void TrackTagCommit( ref TagCommit? topHot, ref TagCommit? lastStable, TagCommit newOne )
        {
            // A branch fake is the base of the branches that contain it only: it is not a repository-wide version.
            if( newOne.IsBranchFake ) return;
            if( topHot == null || topHot.Version < newOne.Version )
            {
                topHot = newOne;
            }
            if( newOne.Version.IsStable 
                && (lastStable == null || lastStable.Version < newOne.Version)
                && (newOne.IsOrHasFakeVersion || !newOne.IsBuildingOrLocal) )
            {
                lastStable = newOne;
            }
        }
    }

}
