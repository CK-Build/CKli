using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.Core;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// <see cref="RepoInfo"/> for version tags related information.
/// </summary>
public sealed partial class VersionTagInfo : RepoInfo
{
    readonly VersionTagPlugin _versionTagPlugin;
    readonly SVersion? _infVersion;
    readonly SVersion? _supVersion;

    [AllowNull] Dictionary<SVersion, TagCommit> _v2C;
    [AllowNull] Dictionary<string, TagCommit> _sha2C;
    [AllowNull] IReadOnlyList<Tag> _removableTags;
    [AllowNull] IReadOnlyList<TagCommit> _branchFakes;
    HotZoneInfo? _hotZone;
    //
    // The +invalid tags are already handled, kept here but not used anymore:
    // one day, may be, we'll remove them but before, we must ensure that the hidden
    // version tags are removed in other repositories...
    //
    Dictionary<SVersion, (SVersion V, Tag T)>? _invalidTags;
    List<((SVersion V, Tag T) T1, (SVersion V, Tag T) T2, TagConflict C)>? _tagConflicts;
    List<(SVersion V, Tag T)>? _badDeprecatedTags;
    List<(SVersion V, Tag T)>? _lightweightOrUnreadableRegularTags;
    bool _hasIssue;
    // Lazy initialization.
    ImmutableArray<TagCommit> _lastStables;
    ImmutableArray<TagCommit> _lastMajorMinorStables;

    internal VersionTagInfo( VersionTagPlugin plugin,
                             Repo repo,
                             SVersion? infVersion,
                             SVersion? supVersion )
           : base( repo )
    {
        _versionTagPlugin = plugin;
        _infVersion = infVersion;
        _supVersion = supVersion;
    }

    internal void Initialize( HotZoneInfo? hotZone,
                              Dictionary<SVersion, TagCommit> v2c,
                              Dictionary<string, TagCommit> sha2c,
                              IReadOnlyList<TagCommit> branchFakes,
                              List<Tag>? removableTags,
                              Dictionary<SVersion, (SVersion V, Tag T)>? invalidTags,
                              List<((SVersion V, Tag T) T1, (SVersion V, Tag T) T2, TagConflict C)>? tagConflicts,
                              List<(SVersion V, Tag T)>? badDeprecatedTags,
                              List<(SVersion V, Tag T)>? lightweightOrUnreadableRegularTags )
    {
        _hotZone = hotZone;
        _v2C = v2c;
        _sha2C = sha2c;
        _branchFakes = branchFakes;
        _removableTags = removableTags ?? [];
        _invalidTags = invalidTags;
        _tagConflicts = tagConflicts;
        _badDeprecatedTags = badDeprecatedTags;
        _lightweightOrUnreadableRegularTags = lightweightOrUnreadableRegularTags;
        _hasIssue = hotZone == null || hotZone.HotZoneIssue != null
                     || lightweightOrUnreadableRegularTags != null
                     || tagConflicts != null
                     || badDeprecatedTags != null;
    }

    /// <summary>
    /// Gets the optional lower limit of the versions configured for this Repo in the VersionTag plugin configuration.
    /// <para>
    /// This is an infimum, not a minimum: when not null, considered versions are strictly greater than this value.
    /// It necessarily is the "-0" lowest prerelease.
    /// </para>
    /// </summary>
    public SVersion? InfVersion => _infVersion;

    /// <summary>
    /// Gets the optional upper limit of the versions configured for this Repo in the VersionTag plugin configuration.
    /// <para>
    /// This is a supremum, not a maximum: when not null, considered versions are strictly lower than this value.
    /// It necessarily is the "-0" lowest prerelease.
    /// </para>
    /// </summary>
    public SVersion? SupVersion => _supVersion;

    /// <summary>
    /// Gets whether this repository has "annoying" issues related to its version tags.
    /// <para>
    /// Non empty <see cref="RemovableTags"/> is not considered annoying.
    /// </para>
    /// </summary>
    [MemberNotNullWhen( false, nameof( HotZone ) )]
    public override bool HasIssue => _hasIssue;

    /// <summary>
    /// Gets the last stable versions from the last stable one to the oldest one.
    /// <para>
    /// <see cref="TagCommit.IsRegularVersion"/> may be false ("+fake" and "+deprecated" appear here).
    /// No "local/" version appears if a published version exists.
    /// A "+fake" version appears in this list only if there is no corresponding published nor "local/" version.
    /// When a "local/" version exists, it exposes the potential <see cref="TagCommit.FakeVersion"/>.
    /// </para>
    /// <para>
    /// When this is empty, then <see cref="HotZone"/> is null and <see cref="HasIssue"/> is true.
    /// </para>
    /// <para>
    /// The <see cref="BranchFakes"/> don't appear here.
    /// </para>
    /// <para>
    /// This can be updated when a TagCommit is removed or inserted.
    /// </para>
    /// </summary>
    public ImmutableArray<TagCommit> LastStables
    {
        get
        {
            if( _lastStables.IsDefault )
            {
                _lastStables = _v2C.Values.Where( tc => tc.Version.IsStable && !tc.IsBranchFake ).Order().ToImmutableArray();
                Throw.DebugAssert( (_lastStables.Length >  0) == (_hotZone != null) );
            }
            return _lastStables;
        }
    }

    /// <summary>
    /// Gets the filtered set of <see cref="LastStables"/> with the maximal <see cref="SVersion.Patch"/>.
    /// <para>
    /// <see cref="TagCommit.IsRegularVersion"/> may be false ("+fake" and "+deprecated" versions appear here).
    /// </para>
    /// </summary>
    public ImmutableArray<TagCommit> LastMajorMinorStables
    {
        get
        {
            if( _lastMajorMinorStables.IsDefault )
            {
                var c = _hotZone?.LastStable;
                if( c == null )
                {
                    _lastMajorMinorStables = [];
                }
                else
                {
                    var b = ImmutableArray.CreateBuilder<TagCommit>();
                    b.Add( c );
                    var cV = c.Version;
                    foreach( var tc in LastStables )
                    {
                        var v = tc.Version;
                        if( v.Major != cV.Major || v.Minor != cV.Minor )
                        {
                            b.Add( tc );
                            cV = v;
                        }
                    }
                    _lastMajorMinorStables = b.DrainToImmutable();
                }
            }
            return _lastMajorMinorStables;
        }
    }

    /// <summary>
    /// Gets the current version: the stable version that this repository currently offers to its consumers.
    /// Its packages can't be deprecated, unless they are tombstones (see <see cref="ITombstoneDetector"/>).
    /// <para>
    /// This is the <see cref="HotZoneInfo.LastStable"/> when it is a published version. When the LastStable
    /// is (or carries) a "+fake", nothing has been published for it yet - a fake announces a version to be
    /// produced - so the current version is the published stable version below it.
    /// </para>
    /// <para>
    /// This is null when this repository has never published a stable version.
    /// </para>
    /// </summary>
    public TagCommit? CurrentStable
    {
        get
        {
            var c = _hotZone?.LastStable;
            if( c == null ) return null;
            if( !c.IsOrHasFakeVersion ) return c;
            // LastStables is ordered from the greatest to the oldest: the first published stable below the
            // fake is the one the consumers use today.
            foreach( var tc in LastStables )
            {
                if( tc.Version < c.Version && !tc.IsOrHasFakeVersion && !tc.IsBuildingOrLocal )
                {
                    return tc;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Gets the "+fake" versions that the root branch doesn't contain (see <see cref="TagCommit.IsBranchFake"/>).
    /// <para>
    /// They are the starting versions of the branches that contain them: they don't take part in the repository-wide
    /// <see cref="HotZoneInfo.LastStable"/> and <see cref="LastStables"/>, they are the <see cref="TagCommitTree.Base"/>
    /// of the trees that contain them. The integration of their branch into the root branch turns them into regular
    /// (root) fakes.
    /// </para>
    /// </summary>
    public IReadOnlyList<TagCommit> BranchFakes => _branchFakes;

    /// <summary>
    /// Gets whether <paramref name="ancestor"/> is <paramref name="commit"/> or one of its parents.
    /// </summary>
    /// <param name="r">The repository.</param>
    /// <param name="ancestor">The candidate ancestor.</param>
    /// <param name="commit">The commit.</param>
    /// <returns>True if <paramref name="commit"/> contains <paramref name="ancestor"/>.</returns>
    public static bool IsAncestorOrSelf( Repository r, Commit ancestor, Commit commit )
    {
        return ancestor.Sha == commit.Sha || r.ObjectDatabase.FindMergeBase( ancestor, commit )?.Sha == ancestor.Sha;
    }

    /// <summary>
    /// Gets the hot zone information. Never null if <see cref="HasIssue"/> is false.
    /// <para>
    /// This is not null as soon as a <see cref="HotZoneInfo.LastStable"/> exists.
    /// When null, a first stable version (greater than <see cref="InfVersion"/>) should be produced.
    /// This fix is handled by the Build plugin (if the root "stable" branch exists) that sets the <see cref="InfVersion"/>+fake tag on
    /// the "stable" branch's tip.
    /// This is done only if there are no <see cref="LightweightOrUnreadableRegularTags"/> (because if a tag can be successfully
    /// rebuilt, then a LastStable will exist).
    /// </para>
    /// </summary>
    public HotZoneInfo? HotZone => _hotZone;

    /// <summary>
    /// Gets a <see cref="TagCommit"/> for a version.
    /// </summary>
    /// <param name="version">The version to find.</param>
    /// <returns>The tag commit if it exists, null otherwise.</returns>
    public TagCommit? GetTagCommit( SVersion version ) => _v2C.GetValueOrDefault( version );

    /// <summary>
    /// Gets a <see cref="TagCommit"/> for a version.
    /// <para>
    /// For "ci.0" version (when <see cref="SVersion.CINumber"/> is 0, this locates the commit of the base version.
    /// The found base may have a <see cref="TagCommit.CI0Version"/>.
    /// </para>
    /// </summary>
    /// <param name="version">The version to find.</param>
    /// <param name="tagCommit">On success, the found tag commit.</param>
    /// <returns>True in success, false if the version doesn't exist.</returns>
    public bool TryGetTagCommit( SVersion version, [NotNullWhen( true )] out TagCommit? tagCommit ) => (tagCommit = GetTagCommit( version )) != null;

    /// <summary>
    /// Gets the versioned tag commit indexed by their <see cref="TagCommit.Sha"/>: at most one
    /// <see cref="TagCommit"/> per commit.
    /// <para>
    /// This index is built once by the <see cref="VersionTagPlugin"/>. A commit produces at most one
    /// version, and that produced version is the entry. A commit may also carry a "+fake" with the same
    /// Major.Minor.Patch (<see cref="SVersion.SameStableAs(SVersion)"/>): the fake is not the entry and
    /// stays reachable by its own version. Any other commit claimed by more than one version tag is
    /// reported as <see cref="TagConflict.MultipleVersionsOnSameCommit"/> and <see cref="HasIssue"/> is
    /// true (this index then keeps the first one seen and must not be trusted until the conflict is fixed).
    /// </para>
    /// </summary>
    public IReadOnlyDictionary<string, TagCommit> TagCommitsBySha => _sha2C;

    /// <summary>
    /// Gets whether producing <paramref name="targetVersion"/> on <paramref name="buildCommit"/> requires a new
    /// commit to be created, because that commit already bears a version that cannot also produce this one
    /// (see <see cref="TagCommit.CanBearVersion(SVersion)"/>).
    /// <para>
    /// This is the single source of truth for that decision and it MUST be used by both sides of the build:
    /// the Build plugin's roadmap calls it to compute the target version (a new commit means one more commit
    /// of depth, hence a greater <see cref="SVersion.CINumber"/>) and its executor calls it to actually create
    /// the commit. If the two ever disagree - the roadmap predicting no new commit while the executor creates
    /// one - the "--ci.N" number is one too low and the version tag no longer sits on the commit it claims,
    /// which surfaces much later as a <see cref="TagConflict.CI0VersionOnOtherCommit"/>.
    /// </para>
    /// </summary>
    /// <param name="buildCommit">The commit that would be built.</param>
    /// <param name="targetVersion">The version to produce.</param>
    /// <param name="reason">The reason why a new commit is required. Null when it is not.</param>
    /// <returns>True if a new commit must be created to carry <paramref name="targetVersion"/>.</returns>
    public bool RequiresNewCommit( Commit buildCommit, SVersion targetVersion, out string? reason )
    {
        if( _sha2C.TryGetValue( buildCommit.Sha, out var already ) )
        {
            reason = already.CanBearVersion( targetVersion );
            return reason != null;
        }
        reason = null;
        return false;
    }

    /// <summary>
    /// Gets all the <see cref="TagCommit"/>, each of them once.
    /// <para>
    /// A TagCommit that holds a <see cref="TagCommit.CI0Version"/> is indexed twice by version (under
    /// its <see cref="TagCommit.Version"/> and under its CI0Version): the second entry is skipped.
    /// </para>
    /// </summary>
    public IEnumerable<TagCommit> AllTagCommits => _v2C.Where( kv => kv.Key != kv.Value.CI0Version ).Select( kv => kv.Value );

    /// <summary>
    /// Enumerates all the versions with the <see cref="Tag"/> that declares them and their associated <see cref="TagCommit"/>.
    /// <list type="bullet">
    ///     <item>
    ///     The <see cref="TagCommit.Version"/>, <see cref="TagCommit.Version"/> and the TagCommit itself for each item
    ///     of <see cref="AllTagCommits"/>.
    ///     </item>
    ///     <item>The <see cref="TagCommit.CI0Version"/> if it is not null.</item>
    ///     <item>
    ///     The version and tag of the <see cref="TagCommit.FakeVersion"/> if it is not null.
    ///     This FakeVersion (only appears on true <see cref="TagCommit.IsBuildingOrLocal"/>) doesn't appear in the <see cref="AllTagCommits"/>.
    ///     </item>
    /// </list>
    /// </summary>
    public IEnumerable<(SVersion Version, Tag Tag, TagCommit Commit)> AllVersions
    {
        get
        {
            foreach( var tc in AllTagCommits )
            {
                yield return (tc.Version, tc.Tag, tc);
                if( tc.CI0Version != null ) yield return (tc.CI0Version, tc.CI0VersionTag!, tc);
                if( tc.FakeVersion != null ) yield return (tc.FakeVersion.Version, tc.FakeVersion.Tag, tc.FakeVersion);
            }
        }
    }

    /// <summary>
    /// Gets the tags that can be removed (at least locally).
    /// </summary>
    public IReadOnlyList<Tag> RemovableTags => _removableTags;

    /// <summary>
    /// Enumerates the "local/" and "building/" releases of this Repo: the versions that exist here and nowhere
    /// else. The <see cref="RemovableTags"/> are considered, as are the <see cref="AllVersions"/>.
    /// <para>
    /// This is a pending development: it has to be published or destroyed (see
    /// <see cref="DestroyLocalReleases(IActivityMonitor, Func{SVersion, bool}?, bool)"/>) before any operation
    /// that would move it from one World to another.
    /// </para>
    /// <para>
    /// This is unrelated to <see cref="HotZoneInfo.LastStable"/>: a "local/" <see cref="TagCommit"/> heads the
    /// <see cref="LastStables"/> only when it carries a <see cref="TagCommit.FakeVersion"/>, so a repository
    /// that offers a published version can perfectly well have pending local releases.
    /// </para>
    /// </summary>
    /// <param name="filter">Optional filter.</param>
    /// <returns>The pending "local/" and "building/" versions (may be empty).</returns>
    public IEnumerable<SVersion> GetLocalReleases( Func<SVersion, bool>? filter = null )
    {
        foreach( var t in _removableTags )
        {
            // It is necessarily a valid SVersion with a valid prefix (otherwise it would have been
            // collected in invalidParsedPrefixTags, nonConformantTags or invalidTags).
            var tagName = t.FriendlyName;
            if( tagName.StartsWith( "local/", StringComparison.Ordinal ) || tagName.StartsWith( "building/", StringComparison.Ordinal ) )
            {
                var v = SVersion.Parse( tagName, allowPrefix: true );
                if( filter == null || filter( v ) ) yield return v;
            }
        }
        foreach( var v in AllVersions.Select( tc => tc.Version ) )
        {
            if( v.IsBuildingOrLocal() && v.BuildMetaData.Length == 0 && (filter == null || filter( v )) )
            {
                yield return v;
            }
        }
    }

    /// <summary>
    /// Gets whether tag conflicts have been found.
    /// </summary>
    public bool HasTagConflicts => _tagConflicts != null;

    /// <summary>
    /// Gets the version tags from which the <see cref="BuildContentInfo"/> cannot be read.
    /// It may be because the tag is not an annotated tag or its <see cref="TagAnnotation.Message"/> is not
    /// parsable by <see cref="BuildContentInfo.TryParse(ReadOnlySpan{char}, out BuildContentInfo?)"/>.
    /// <para>
    /// The Build plugin exposes this as an automatic issue by offering to compile the commits to restore
    /// their build content info.
    /// </para>
    /// </summary>
    public IReadOnlyList<(SVersion V, Tag T)>? LightweightOrUnreadableRegularTags => _lightweightOrUnreadableRegularTags;

    /// <summary>
    /// Checks that <see cref="HasTagConflicts"/> is false or emits an error that invites
    /// the user to use 'ckli issue' and returns false. 
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>True if no tag conflict exist, false otherwise.</returns>
    public bool CheckNoTagConflicts( IActivityMonitor monitor )
    {
        if( _tagConflicts != null )
        {
            monitor.Error( $"""
                    There are existing tag conflicts in '{Repo.DisplayPath}'. They must be (manually) fixed before.
                    Use 'ckli issue' to see them.
                    """ );
            return false;
        }
        return true;
    }

    /// <summary>
    /// Finds the first version tag in a commit list.
    /// </summary>
    /// <param name="commits">The list of commits to lookup.</param>
    /// <returns>The first match or null.</returns>
    public TagCommit? FindFirst( IEnumerable<Commit> commits )
    {
        var index = _sha2C;
        foreach( Commit c in commits )
        {
            if( index.TryGetValue( c.Sha, out var tc ) )
            {
                return tc;
            }
        }
        return null;
    }

    /// <summary>
    /// Destroys all "local/" or "building/" releases for which <paramref name="filter"/> returns true.
    /// Note that <see cref="RemovableTags"/> if any are considered but <see cref="HasTagConflicts"/> must be false
    /// otherwise an <see cref="InvalidOperationException"/> is throw.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="filter">Optional filter.</param>
    /// <param name="removeFromNuGetGlobalCache">
    /// False to let the packages in the NuGet global cache (if they exists).
    /// The global cache is "%userprofile%\.nuget\packages" on windows and "~/.nuget/packages" on Mac/Linux.
    /// </param>
    /// <returns>
    /// True on success, false on error (one of the assets cannot be properly deleted).
    /// </returns>
    public bool DestroyLocalReleases( IActivityMonitor monitor, Func<SVersion, bool>? filter, bool removeFromNuGetGlobalCache = true )
    {
        Throw.CheckState( !HasTagConflicts );
        bool success = true;
        var cleanupLocals = GetLocalReleases( filter ).ToList();
        if( cleanupLocals.Count > 0 )
        {
            using( monitor.OpenInfo( $"""
                Destroying {cleanupLocals.Count} "local/" versions in '{Repo.DisplayPath}':
                {cleanupLocals.Select( v => v.ParsedText ).Concatenate()}.
                """ ) )
            {
                foreach( var local in cleanupLocals )
                {
                    success &= DestroyLocalRelease( monitor, local, removeFromNuGetGlobalCache );
                }
            }
        }
        return success;
    }

    /// <summary>
    /// Destroys a "building/" or "local/" released version. The version tag is deleted, any artifacts are removed.
    /// <para>
    /// This is idempotent (if the "building/" or "local/" version tag doesn't exist, nothing is done).
    /// </para>
    /// The <paramref name="version"/> can appear in the <see cref="RemovableTags"/> but <see cref="HasTagConflicts"/> must
    /// be false otherwise an <see cref="InvalidOperationException"/> is throw.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="version">
    /// The "building/" or "local/" release to destroy.
    /// <see cref="SVersion.IsCSVersion"/> must be true and <see cref="SVersion.BuildMetaData"/> must be empty.
    /// </param>
    /// <param name="removeFromNuGetGlobalCache">
    /// False to let the package in the NuGet global cache (if it exists).
    /// The global cache is "%userprofile%\.nuget\packages" on windows and "~/.nuget/packages" on Mac/Linux.
    /// </param>
    /// <returns>
    /// True on success, false on error: the <paramref name="version"/> is a +fake or +deprecated one, or
    /// the assets cannot be properly deleted.
    /// </returns>
    public bool DestroyLocalRelease( IActivityMonitor monitor, SVersion version, bool removeFromNuGetGlobalCache = true )
    {
        Throw.CheckState( !HasTagConflicts );

        // Usual case: the version maps to a TagCommit.
        if( !TryGetFromTagCommit( monitor, _v2C, version, out var tag, out var v, out var tagCommit ) )
        {
            return false;
        }
        if( tagCommit == null )
        {
            // Not found: there is no TagCommit for the version. It can be a removable tag: this is not an optimized
            // path but we don't care.
            (tag, v) = _removableTags.Select( t => (T: t, V: SVersion.Parse( t.FriendlyName, allowPrefix: true )) )
                                     .FirstOrDefault( tv => tv.V == version );
            if( tag == null )
            {
                monitor.Info( $"Version tag 'building/v{version}' or 'local/v{version}' not found. Skipped DestroyLocalRelease." );
                return true;
            }
        }
        Throw.DebugAssert( "We have a Tag and its Version (and may be a TagCommit).", tag != null && v != null );
        if( !v.IsBuildingOrLocal() )
        {
            monitor.Warn( $"Existing versioned tag '{tag.FriendlyName}' is not 'building/' or 'local/'. Skipped DestroyLocalRelease." );
            return true;
        }
        if( v.HasFakeMetadata || v.HasDeprecatedMetadata )
        {
            monitor.Error( $"DestroyLocalRelease failed: tag '{tag.FriendlyName}' must not be +fake or +deprecated." );
            return false;
        }
        // Extracts the content.
        BuildContentInfo? tagContent;
        if( tagCommit != null )
        {
            tagContent = tagCommit.BuildContentInfo;
            Throw.DebugAssert( """
                If we are on the ci.0, then we have the BuildContentInfo of the ci.0.
                If we are on the TagCommit, then it is not Fake (filtered above), so we have a content.
                """, tagContent != null );
        }
        else
        {
            if( !BuildContentInfo.TryParse( tag.Annotation?.Message, out tagContent ) )
            {
                if( tag.Annotation == null )
                {
                    monitor.Error( $"Existing removable versioned tag '{tag.FriendlyName}' is a lightweight tag. Skipped DestroyLocalRelease." );
                }
                else
                {
                    monitor.Error( $"Existing removable versioned tag '{tag.FriendlyName}' has an invalid content. Skipped DestroyLocalRelease." );
                }
                return false;
            }
        }

        if( tagCommit != null ) RemoveTagCommit( monitor, version );
        return _versionTagPlugin.DoDestroyLocalRelease( monitor, Repo, tag, version, tagContent, removeFromNuGetGlobalCache );

        static bool TryGetFromTagCommit( IActivityMonitor monitor,
                                         Dictionary<SVersion, TagCommit> v2C,
                                         SVersion requestedVersion,
                                         out Tag? tag,
                                         out SVersion? v,
                                         out TagCommit? tagCommit )
        {
            tag = null;
            v = null;
            if( !v2C.TryGetValue( requestedVersion, out tagCommit ) )
            {
                return true;
            }
            // Use the right (tag,version).
            if( requestedVersion == tagCommit.CI0Version )
            {
                Throw.DebugAssert( tagCommit.CI0VersionTag != null );
                tag = tagCommit.CI0VersionTag;
                v = tagCommit.CI0Version;
            }
            else
            {
                tag = tagCommit.Tag;
                v = tagCommit.Version;
            }
            return true;
        }
    }


    /// <summary>
    /// Used by build: this checks that the <paramref name="buildCommit"/> can be built with <paramref name="version"/>.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="buildCommit">The build commit selected by the build.</param>
    /// <param name="version">The target version. This is necessarily a "local/" prefixed version.</param>
    /// <param name="allowRebuildVersion">
    /// True to allow the target <paramref name="version"/> to already exist on another commit.
    /// This is the "force rebuild" of the Build plugin. When the published version is already tagged on
    /// the <paramref name="buildCommit"/>, the version topology rules (no gaps, base version in the parents)
    /// are not checked: the version already exists.
    /// </param>
    /// <returns>The commit build info on success, null on error.</returns>
    public CommitBuildInfo? TryGetCommitBuildInfo( IActivityMonitor monitor, Commit buildCommit, SVersion version, bool allowRebuildVersion )
    {
        // Preconditions for any commit.
        if( !CanBuildAnyCommit( monitor, buildCommit, version, allowRebuildVersion ) )
        {
            return null;
        }
        // Considering the existing versions, whatever the build process is, there are some invariants
        // that must be respected.
        // - There must be no gaps between major.minor.patch increments.
        // - Whatever the version is (stable, pre or post release - the ones with the -- trick), the immediate
        //   previous stable release must exist and appear in the commit parents.
        //
        // To handle exceptions, this is where the "+fake" build meta data is considered: we strictly enforce the rules
        // but a "+fake" tag on any commit circumvents the rule and de facto publicly documents the exception.
        //
        // When there is no stable release at all in the ]InfVersion?,SupVersion?[ range: we allow the target
        // version to be anywhere in the range.
        //
        // These invariants govern the creation of a version. Rebuilding a published version on the commit that
        // already bears its tag creates nothing (it only recomputes the tag content): the history is what it is.
        // Checking them there would fail on the first version (it has no base) or after a gap in the old history.
        if( _hotZone != null && !(allowRebuildVersion && IsPublishedVersionTaggedOn( buildCommit, version )) )
        {
            TagCommit? baseCommit = FindBaseCommitByVersion( monitor, buildCommit, version );
            if( baseCommit == null )
            {
                return null;
            }
            var div = Repo.GitRepository.Repository.ObjectDatabase.CalculateHistoryDivergence( baseCommit.Commit, buildCommit );
            if( div.AheadBy is not 0 )
            {
                monitor.Error( $"""
                Invalid Commit/Version topology in '{Repo.DisplayPath}'.

                To build the version 'v{version}', the commit '{buildCommit.Sha}' must be a parent of commit '{baseCommit.Sha}' with version 'v{baseCommit.Version}' built on {baseCommit.Commit.Committer.When}.
                """ );
                return null;
            }
        }
        return new CommitBuildInfo( this, version, buildCommit );
    }

    // The tag can be a valid version tag or a lightweight/unreadable one that is being rebuilt: these are
    // not TagCommit, any tag on the commit is considered. Tags with a build metadata (+fake, +deprecated,
    // +invalid) don't count.
    bool IsPublishedVersionTaggedOn( Commit buildCommit, SVersion version )
    {
        if( version.IsBuildingOrLocal() ) return false;
        foreach( var t in Repo.GitRepository.Repository.Tags )
        {
            if( t.PeeledTarget.Sha != buildCommit.Sha ) continue;
            var v = SVersion.ParseNoThrow( t.FriendlyName );
            if( v.IsValid && v.BuildMetaData.Length == 0 && !v.IsBuildingOrLocal() && v == version )
            {
                return true;
            }
        }
        return false;
    }

    bool CanBuildAnyCommit( IActivityMonitor monitor, Commit buildCommit, SVersion version, bool allowRebuildVersion )
    {
        if( !CheckNoTagConflicts( monitor ) )
        {
            return false;
        }
        if( (_supVersion != null && version >= _supVersion) || version <= _infVersion )
        {
            monitor.Error( $"""
                    Version 'v{version}' is out of the configured InfVersion="{_infVersion}" SupVersion="{_supVersion}") in '{Repo.DisplayPath}'.
                    """ );
            return false;
        }
        if( _v2C.TryGetValue( version, out var exists ) )
        {
            // If the version is found and is a +fake, then it is valid: there's nothing more to check as the
            // build commit can be the one that carries the +fake or not.
            if( exists.IsFakeVersion )
            {
                Throw.DebugAssert( "The version is the exists tag and a +fake is always stable.", version.IsStable );
                return true;
            }
            // The existing version tag must not be "+deprecated" one.
            if( !exists.CheckDeprecatedVersion( monitor ) )
            {
                return false;
            }
            // The version has already been produced. The buildCommit must be the same as the original version
            // unless the caller explicitly allows the version to move to another commit.
            if( exists.Commit.Sha != buildCommit.Sha && !allowRebuildVersion )
            {
                monitor.Error( ActivityMonitor.Tags.ToBeInvestigated, $"""
                    Invalid build commit '{buildCommit.Sha}' for version 'v{version}' in '{Repo.DisplayPath}'.
                    This version has already been produced by commit '{exists.Sha}' on {exists.Commit.Committer.When}.

                    This is an error of the Build process itself: allowRebuildVersion must be explicitly set.
                    """ );
                return false;
            }
            return true;
        }
        // This is a new version. The build process must have checked that the build commit is not already associated to
        // an incompatible version.
        if( _sha2C.TryGetValue( buildCommit.Sha, out var already ) )
        {
            var msg = already.CanBearVersion( version );
            if( msg != null )
            {
                monitor.Error( msg );
                return false;
            }
        }
        return true;

    }

    TagCommit? FindBaseCommitByVersion( IActivityMonitor monitor, Commit buildCommit, SVersion version )
    {
        // A branch fake is the base of the versions it declares on the commits that contain it (the versions of
        // the branch it has been set on). It is not in the LastStables: it is looked up first.
        TagCommit? baseCommit = _branchFakes.FirstOrDefault( f => f.Version.SameStableAs( version )
                                                                  && IsAncestorOrSelf( Repo.GitRepository.Repository, f.Commit, buildCommit ) );
        if( baseCommit != null )
        {
            return baseCommit;
        }
        if( version.Patch == 0 )
        {
            if( version.Minor == 0 )
            {
                // New version is "Major.0.0".
                baseCommit = LastStables.FirstOrDefault( tc => tc.Version.Major < version.Major
                                                               || (tc.IsOrHasFakeVersion && tc.Version.SameStableAs( version )) );
                if( baseCommit == null )
                {
                    monitor.Error( $"""
                        Invalid version 'v{version}': there is no stable version 'v{version.Major - 1}.X.Y' in '{Repo.DisplayPath}'.

                        {AllowFakeMessage( buildCommit, version.Major, 0, 0, "new \"retroactive\" major version" )}
                        """ );
                    return null;
                }
                if( !baseCommit.IsOrHasFakeVersion && baseCommit.Version.Major != version.Major - 1 )
                {
                    monitor.Error( $"""
                        Invalid version 'v{version}': the closest major is 'v{baseCommit.Version}' in '{Repo.DisplayPath}'.

                        {AllowFakeMessage( buildCommit, version.Major, 0, 0, "gap between majors" )}
                        """ );
                    return null;
                }
            }
            else
            {
                // New version is "Major.Minor.0".
                baseCommit = LastStables.FirstOrDefault( tc => tc.Version.Major == version.Major && tc.Version.Minor < version.Minor
                                                               || (tc.IsOrHasFakeVersion && tc.Version.SameStableAs( version )) );
                if( baseCommit == null )
                {
                    monitor.Error( $"""
                        Invalid version 'v{version}': there is no stable version 'v{version.Major}.{version.Minor - 1}.X' in '{Repo.DisplayPath}'.

                        {AllowFakeMessage( buildCommit, version.Major, version.Minor, 0, "new \"retroactive\" major.minor version (but this is really weird)" )}
                        """ );
                    return null;
                }
                if( !baseCommit.IsOrHasFakeVersion && baseCommit.Version.Minor != version.Minor - 1 )
                {
                    monitor.Error( $"""
                        Invalid version 'v{version}': the closest minor is 'v{baseCommit.Version}' in '{Repo.DisplayPath}'.

                        {AllowFakeMessage( buildCommit, version.Major, version.Minor, 0, "gap between minors" )}                        
                        """ );
                    return null;
                }
            }
        }
        else
        {
            // New version is "Major.Minor.Patch".
            baseCommit = LastStables.FirstOrDefault( tc => tc.Version.Major == version.Major
                                                           && tc.Version.Minor == version.Minor
                                                           && tc.Version.Patch < version.Patch
                                                           || (tc.IsOrHasFakeVersion && tc.Version.SameStableAs( version )) );
            if( baseCommit == null )
            {
                monitor.Error( $"""
                        Invalid version 'v{version}': there is no stable version 'v{version.Major}.{version.Minor}.X' in '{Repo.DisplayPath}'.

                        {AllowFakeMessage( buildCommit, version.Major, version.Minor, version.Patch, "new \"retroactive\" version (but this is really weird)" )}
                        """ );
                return null;
            }
            if( !baseCommit.IsOrHasFakeVersion && baseCommit.Version.Patch != version.Patch - 1 )
            {
                monitor.Error( $"""
                        Invalid version 'v{version}': the closest patch is 'v{baseCommit.Version}' in '{Repo.DisplayPath}'.

                        {AllowFakeMessage( buildCommit, version.Major, version.Minor, version.Patch, "gap between patches" )}
                        """ );
                return null;
            }
        }
        return baseCommit;
    }

    static string AllowFakeMessage( Commit buildCommit,
                                    int fakeMajor,
                                    int fakeMinor,
                                    int fakePatch,
                                    string what )
    {
        return $"""
                If this is intended, you can tag the commit '{buildCommit.Sha}' (or one of its parents) with a fake version tag:
                'v{fakeMajor}.{fakeMinor}.{fakePatch}+fake'

                This will (exceptionally!) allow this {what}.
                """;
    }

    internal TagCommit AddReleaseBuildTag( SVersion version, Commit buildCommit, Tag t, BuildContentInfo contentInfo )
    {
        // We may be here on a "local/" version or not. Nominal case is "local/" (we are building through the Roadmap
        // or the FixWorkflow) but when rebuilding LightweightOrUnreadableRegularTags, there's no TagCommit for
        // the bad tag. 
        Throw.DebugAssert( "The 'ci.0' is on an existing TagCommit.", version.CINumber != 0 );
        Throw.DebugAssert( !_v2C.ContainsKey( version ) );
        Throw.DebugAssert( "This must have been checked by TryGetCommitBuildInfo.",
                           !_sha2C.TryGetValue( buildCommit.Sha, out var exist ) || exist.IsFakeVersion );

        var newOne = new TagCommit( this, version, buildCommit, t, contentInfo, deprecatedInfo: null );
        _v2C.Add( version, newOne );
        // The build commit may be the one that carries the "+fake". If the fake is for this very version, the
        // new TagCommit takes over the "by sha" entry and the fake is attached to it (keeping the version
        // available until it is published). If the fake is for another version, it keeps its own v2c entry:
        // the build has already checked through CanBearVersion that this version is based on it.
        if( _sha2C.TryGetValue( newOne.Sha, out var fake ) )
        {
            Throw.DebugAssert( fake.IsFakeVersion );
            if( fake.Version == version && newOne.IsBuildingOrLocal )
            {
                newOne.SetFake( fake );
            }
        }
        _sha2C[newOne.Sha] = newOne;
        if( version.IsStable && !_lastStables.IsDefault )
        {
            var idx = _lastStables.BinarySearch( newOne );
            Throw.DebugAssert( idx < 0 );
            _lastStables = _lastStables.Insert( ~idx, newOne );
            _lastMajorMinorStables = default;
        }
        return newOne;
    }

    /// <summary>
    /// Removes the tag commit (not the Git tag from the repository).
    /// Handles the <see cref="AllTagCommits"/> and <see cref="TagCommitsBySha"/>.
    /// <para>
    /// If the removed version is the <see cref="HotZoneInfo.LastStable"/>, the <see cref="HotZone"/> is set to null.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="version">The version to remove.</param>
    /// <returns>The removed tag commit if it has been removed.</returns>
    internal TagCommit? RemoveTagCommit( IActivityMonitor monitor, SVersion version )
    {
        if( _v2C.Remove( version, out var tc ) )
        {
            if( version == tc.CI0Version )
            {
                tc.ClearCI0VersionTag();
            }
            else
            {
                // A same-version "+fake" is on its own commit, so it never takes over this entry.
                _sha2C.Remove( tc.Sha );
                if( version.IsStable && !_lastStables.IsDefault )
                {
                    var idx = _lastStables.BinarySearch( tc );
                    Throw.DebugAssert( idx >= 0 );
                    _lastStables = _lastStables.RemoveAt( idx );
                    _lastMajorMinorStables = default;
                    if( _hotZone != null && !_hotZone.OnTagCommitRemoved( tc ) )
                    {
                        monitor.Info( $"Removed {tc} that is the current LastStable in '{Repo.DisplayPath}': the HotZone has been disabled." );
                        _hotZone = null;
                    }
                }
            }
        }
        return tc;
    }

    internal void CollectIssues( IActivityMonitor monitor, ScreenType screenType, Action<World.Issue> collector )
    {
        if( _tagConflicts != null )
        {
            foreach( var conflict in _tagConflicts.GroupBy( c => c.C ) )
            {
                switch( conflict.Key )
                {
                    case TagConflict.DuplicateInvalidTag:
                        collector( World.Issue.CreateManual( $"Found {conflict.Count()} +invalid with the same version.",
                            screenType.Text( $"""
                                        {conflict.Select( c => $" - {ToString( c.T1 )} / {ToString( c.T2 )}" ).Concatenate( Environment.NewLine )}
                                        This should be fixed manually.
                                        """ ),
                            Repo ) );
                        break;
                    case TagConflict.InvalidTagOnWrongCommit:
                        collector( World.Issue.CreateManual( $"Found {conflict.Count()} misplaced +invalid.",
                            screenType.Text( $"""
                                        {conflict.Select( c => $" - Tag {ToString( c.T1 )} invalidates the version {ToString( c.T2 )}." ).Concatenate( Environment.NewLine )}
                                        This should be fixed manually.
                                        """ ),
                            Repo ) );
                        break;
                    case TagConflict.SameVersionOnDifferentCommit:
                        collector( World.Issue.CreateManual( $"Found {conflict.Count()} same version tag on different commits.",
                            screenType.Text( $"""
                                        {conflict.Select( c => $" - {ToString( c.T1 )} / {ToString( c.T2 )}" ).Concatenate( Environment.NewLine )}
                                        This should be fixed manually.
                                        """ ),
                            Repo ) );
                        break;
                    case TagConflict.CI0VersionOnOtherCommit:
                        collector( World.Issue.CreateManual( $"Found {conflict.Count()} 'ci.0' version tag on unrelated commits.",
                            screenType.Text( $"""
                                        {conflict.Select( c => $" - {ToString( c.T1 )} is on {ToString( c.T2 )}" ).Concatenate( Environment.NewLine )}
                                        This should be fixed manually.
                                        """ ),
                            Repo ) );
                        break;
                    case TagConflict.MultipleVersionsOnSameCommit:
                        collector( World.Issue.CreateManual( $"Found {conflict.Count()} commits bearing more than one version.",
                            screenType.Text( $"""
                                        {conflict.Select( c => $" - {ToString( c.T1 )} and {ToString( c.T2 )}" ).Concatenate( Environment.NewLine )}
                                        A commit produces at most one version. A '+fake' may share the commit of a version that
                                        is based on it, but a '+fake' declaring an unrelated future version must be set on a
                                        PARENT of the commit that carries the released version, never on it.
                                        This should be fixed manually.
                                        """ ),
                            Repo ) );
                        break;
                    case TagConflict.DuplicatedVersionTag:
                        collector( World.Issue.CreateManual( $"Found {conflict.Count()} ambiguous version tags.",
                            screenType.Text( $"""
                                        {conflict.Select( c => $" - '{c.T1.V.ParsedText}' and '{c.T2.V.ParsedText}' on '{c.T1.T.Target.Sha}'." ).Concatenate( Environment.NewLine )}
                                        This should be fixed manually.
                                        """ ),
                            Repo ) );
                        break;
                }
            }
        }
        if( _removableTags.Count > 0 )
        {
            collector( new RemovableVersionTagIssue(
                                $"Found {_removableTags.Count} removable version tags.",
                                screenType.Text( $"""
                                {_removableTags.Select( t => t.FriendlyName ).Concatenate()}

                                This will be fixed by deleting them locally: a fetch from the remote will make them reappear.
                                To really remove them, the tag should be deleted from the remote origin and local +invalid
                                tags that replace them should be pushed. Use the command 'ckli tag push/pull/list/delete' to publish
                                version tags to the remote origin.
                                """ ),
                                Repo,
                                _removableTags,
                                _versionTagPlugin.AutoFixRemovableTag ) );
        }
        if( _badDeprecatedTags != null )
        {
            collector( new RemovableVersionTagIssue(
                                $"Found {_badDeprecatedTags.Count} invalid +deprecated tags.",
                                screenType.Text( $"""
                                {_badDeprecatedTags.Select( t => t.T.FriendlyName ).Concatenate()}

                                Deprecated tags must be annotated tags with a content that describe the deprecation.
                                This will be fixed by deleting them locally.
                                """ ),
                                Repo,
                                [.. _badDeprecatedTags.Select( t => t.T )],
                                implicitIssue: false ) );
        }
        if( _hotZone != null && _hotZone.HotZoneIssue != null )
        {
            collector( _hotZone.HotZoneIssue );
        }
        // Last but not least, the versioned tags that are perfectly valid BUT:
        // - Appear in the Published database with a different content
        //      => The manual issue _publishedReleaseContentIssue above.
        //      - (When the version appear in Local database and the content differ, the database is updated with the tag content.)
        // - Other issues are handled by the BuildPlugin:
        //   - A tag that doesn't appear in the Published database nor in the Local database => This is more a Debug.Assert
        //     than an issue (content are inserted or updated in the Local database when VersionInfoTag are created).
        //   - A tag that appears in the Local database but miss some of their assets in our $Local/ folder
        //     => The BuildPlugin will emit a "rebuild issue".
        //

        static string ToString( (SVersion V, Tag T) t ) => $"'{t.V.ParsedText}' on '{t.T.Target}'";
    }
}

