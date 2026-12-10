using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.BranchModel.Plugin;
using CKli.Core;
using LibGit2Sharp;
using System;
using System.Diagnostics.CodeAnalysis;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// Captures a <see cref="Commit"/> and its version <see cref="Tag"/>.
/// <para>
/// This is comparable but reverts the <see cref="SVersion.CompareTo(SVersion?)"/> order.
/// </para>
/// </summary>
public sealed class TagCommit : IComparable<TagCommit>, IEquatable<TagCommit>, BranchModel.Plugin.ITagCommit
{
    readonly VersionTagInfo _versionRepoInfo;
    readonly Commit _commit;
    readonly string _sha;
    SVersion _version;
    Tag _tag;
    Tag? _ci0Tag;
    SVersion? _ci0Version;
    string? _message;
    BuildContentInfo? _buildContentInfo;
    DeprecatedTagInfo? _deprecatedInfo;
    Tag? _deprecatedTag;
    TagCommit? _fakeVersion;
    bool _isBranchFake;

    internal TagCommit( VersionTagInfo repoInfo,
                        SVersion version,
                        Commit commit,
                        Tag tag,
                        BuildContentInfo? contentInfo,
                        DeprecatedTagInfo? deprecatedInfo )
    {
        Throw.DebugAssert( "Only fake version can have no content info.", version.HasFakeMetadata == (contentInfo == null) );
        _versionRepoInfo = repoInfo;
        _version = version;
        _commit = commit;
        _tag = tag;
        _buildContentInfo = contentInfo;
        _deprecatedInfo = deprecatedInfo;
        if( deprecatedInfo != null ) _deprecatedTag = tag;
        _sha = commit.Sha;
    }

    /// <summary>
    /// Attaches the "+deprecated" tag of a partially deprecated release to its regular version tag:
    /// the release stays a regular one for the packages that are not deprecated.
    /// </summary>
    internal void AttachPartialDeprecation( TagCommit deprecated )
    {
        Throw.DebugAssert( deprecated._deprecatedInfo != null && !deprecated._deprecatedInfo.IsWholeRelease );
        Throw.DebugAssert( _deprecatedInfo == null && !_version.HasDeprecatedMetadata );
        _deprecatedInfo = deprecated._deprecatedInfo;
        _deprecatedTag = deprecated._tag;
    }

    internal void SetFake( TagCommit fake )
    {
        // The fake carries the SAME version as this "building/" or "local/" one: the "+fake" was set on a
        // commit and the version has since been built there or on a descendant. This is the initial version
        // bootstrap ('v0.0.0+fake' on "stable", 'building/v0.0.0' on the "dev/stable" tip) and the link is
        // what makes this TagCommit eligible as the VersionTagInfo.LastStables head.
        // A "+fake" that carries a DIFFERENT version than another tag of the same commit is not attached:
        // it is a TagConflict.MultipleVersionsOnSameCommit (see VersionTagPlugin.Create).
        Throw.DebugAssert( fake.IsFakeVersion && fake._version == _version && IsBuildingOrLocal && _fakeVersion == null );
        _fakeVersion = fake;
    }

    /// <summary>
    /// Gets the repository.
    /// </summary>
    public Repo Repo => _versionRepoInfo.Repo;

    /// <summary>
    /// Gets the version.
    /// </summary>
    public SVersion Version => _version;

    /// <summary>
    /// Gets the commit.
    /// </summary>
    public Commit Commit => _commit;

    /// <summary>
    /// Gets this commit sha.
    /// </summary>
    public string Sha => _sha;

    /// <summary>
    /// Gets whether this version tag is "+fake" one: it is here only
    /// to enables gaps between versions that would otherwise be rejected.
    /// </summary>
    [MemberNotNullWhen( false, nameof( BuildContentInfo ) )]
    public bool IsFakeVersion => _version.HasFakeMetadata;

    /// <summary>
    /// Gets whether <see cref="IsFakeVersion"/> is true or an associated <see cref="FakeVersion"/> exists.
    /// </summary>
    public bool IsOrHasFakeVersion => _version.HasFakeMetadata || _fakeVersion != null;

    /// <summary>
    /// Gets whether this is a "+fake" that the root branch doesn't contain: it has been set on a hot branch
    /// (typically by "ckli project move" on an "explo/" branch) and it is the starting version of the branches
    /// that contain it only. It reaches the root branch with the integration of its branch.
    /// <para>
    /// A branch fake never is the <see cref="VersionTagInfo.HotZoneInfo.LastStable"/> and doesn't appear in the
    /// <see cref="VersionTagInfo.LastStables"/>: it is the <see cref="TagCommitTree.Base"/> of the trees that contain it.
    /// See <see cref="VersionTagInfo.BranchFakes"/>.
    /// </para>
    /// </summary>
    public bool IsBranchFake => _isBranchFake;

    internal void SetBranchFake()
    {
        Throw.DebugAssert( IsFakeVersion );
        _isBranchFake = true;
    }

    const string _branchLinePrefix = "Branch: ";
    const string _devBranchLinePrefix = "DevBranch: ";

    /// <summary>
    /// Gets the name of the branch on which this "+fake" has been set, when it records it: a branch fake created by
    /// <see cref="VersionTagPlugin.BumpVersion"/> is an annotated tag whose message names its branch and its "dev/"
    /// branch. Null for a lightweight "+fake" (a root fake, or one created by hand).
    /// </summary>
    public string? RecordedBranchName => ReadRecordedLine( _branchLinePrefix );

    /// <summary>
    /// Gets the name of the "dev/" branch of the <see cref="RecordedBranchName"/>. Null if not recorded.
    /// </summary>
    public string? RecordedDevBranchName => ReadRecordedLine( _devBranchLinePrefix );

    string? ReadRecordedLine( string prefix )
    {
        if( !IsFakeVersion ) return null;
        var message = _tag.Annotation?.Message;
        if( message == null ) return null;
        foreach( var line in message.Split( '\n' ) )
        {
            if( line.StartsWith( prefix, StringComparison.Ordinal ) )
            {
                var name = line.Substring( prefix.Length ).Trim();
                return name.Length > 0 ? name : null;
            }
        }
        return null;
    }

    internal static string CreateBranchFakeMessage( BranchName branch ) => $"{_branchLinePrefix}{branch.Name}\n{_devBranchLinePrefix}{branch.DevName}\n";

    /// <summary>
    /// Gets whether this version is a "building/" or "local/" one.
    /// </summary>
    public bool IsBuildingOrLocal => _version.IsBuildingOrLocal();

    /// <summary>
    /// Gets whether this release is deprecated as a whole: every package it produced is deprecated.
    /// <see cref="DeprecatedInfo"/> is necessarily not null.
    /// <para>
    /// A partially deprecated release is not a deprecated version: it stays a regular one for the packages
    /// that are not deprecated (see <see cref="HasDeprecatedPackages"/>).
    /// </para>
    /// </summary>
    [MemberNotNullWhen( true, nameof( DeprecatedInfo ) )]
    public bool IsDeprecatedVersion => _deprecatedInfo != null && _deprecatedInfo.IsWholeRelease;

    /// <summary>
    /// Gets whether at least one package of this release is deprecated: a "+deprecated" tag exists.
    /// <see cref="DeprecatedInfo"/> is necessarily not null.
    /// </summary>
    [MemberNotNullWhen( true, nameof( DeprecatedInfo ) )]
    public bool HasDeprecatedPackages => _deprecatedInfo != null;

    /// <summary>
    /// Gets whether this release is dead: it is deprecated as a whole and every package it produced is dead.
    /// </summary>
    public bool IsDeadVersion => _deprecatedInfo != null && _deprecatedInfo.IsDeadRelease;

    /// <summary>
    /// Gets the deprecated info parsed from the "+deprecated" tag if <see cref="HasDeprecatedPackages"/> is true.
    /// </summary>
    public DeprecatedTagInfo? DeprecatedInfo => _deprecatedInfo;

    /// <summary>
    /// Gets the "+deprecated" tag if <see cref="HasDeprecatedPackages"/> is true. It is the <see cref="Tag"/>
    /// when the "+deprecated" tag replaced the regular one (or when the regular one is missing).
    /// </summary>
    public Tag? DeprecatedTag => _deprecatedTag;

    /// <summary>
    /// Gets whether this version tag is not a "+fake" nor a "+deprecated" one.
    /// </summary>
    [MemberNotNullWhen( true, nameof( BuildContentInfo ) )]
    public bool IsRegularVersion => !IsDeprecatedVersion && !IsFakeVersion;

    /// <summary>
    /// The tag object.
    /// </summary>
    public Tag Tag => _tag;

    /// <summary>
    /// Gets the "--ci.0" or ".ci.0" tag if one exists for this TagCommit. If it exists, it is necessarily
    /// the <see cref="SVersion.CINumber"/> = 0 for this <see cref="Version"/> (and this version is not itself a CI version).
    /// <para>
    /// Note that, by design, this <see cref="BuildContentInfo"/> applies to the ci.0 tag.
    /// </para>
    /// </summary>
    public Tag? CI0VersionTag => _ci0Tag;

    /// <summary>
    /// Gets the the "--ci.0" or ".ci.0" parsed <see cref="CI0VersionTag"/>.
    /// </summary>
    public SVersion? CI0Version => _ci0Version;

    /// <summary>
    /// Gets the version that a CI build considers for this TagCommit: the <see cref="CI0Version"/> if it exists,
    /// except when it has been superseded by this <see cref="Version"/>.
    /// <para>
    /// A "v1.0.0--ci.0" produced on a "v1.0.0+fake" is the version while the fake is alive (<see cref="IsOrHasFakeVersion"/>),
    /// but once the fake has been replaced on the same commit by its published "v1.0.0", this greater Version wins.
    /// </para>
    /// </summary>
    public SVersion CIVersion => _ci0Version != null && (IsOrHasFakeVersion || _ci0Version > _version) ? _ci0Version : _version;

    /// <summary>
    /// Gets the "+fake" TagCommit that carries this same <see cref="Version"/> if it exists.
    /// This is available only when <see cref="IsBuildingOrLocal"/> is true.
    /// <para>
    /// The "+fake" was set on a commit and this version has since been built there or on a descendant: this
    /// is the initial version bootstrap ("v0.0.0+fake" on the "stable" branch, "building/v0.0.0" on the
    /// "dev/stable" tip), and the link is what makes this TagCommit eligible as the head of
    /// <see cref="VersionTagInfo.LastStables"/>. Such a fake has no entry of its own in the "by version"
    /// index (its version key is taken by this TagCommit), so this property is the only way to reach it.
    /// </para>
    /// <para>
    /// A "+fake" is never attached because of its commit. A commit may legitimately carry a "+fake" plus a
    /// different version with the same Major.Minor.Patch (<see cref="SVersion.SameStableAs(SVersion)"/>) -
    /// typically a prerelease or CI version of the very version the fake declares: the fake then simply
    /// keeps its own version entry. A "+fake" next to any OTHER version is nonsense in both directions (a
    /// released version's future fake belongs on one of its parents, and a commit carrying a "+fake" cannot
    /// have produced another version) and is reported as a
    /// <see cref="TagConflict.MultipleVersionsOnSameCommit"/>.
    /// </para>
    /// </summary>
    public TagCommit? FakeVersion => _fakeVersion;

    /// <summary>
    /// Gets the tag's message if this <see cref="Tag"/> is an Annotated tag. Null otherwise.
    /// </summary>
    public string? TagMessage => _message ??= _tag.Annotation?.Message;

    /// <summary>
    /// Gets the build content info. Null if <see cref="IsFakeVersion"/> is true and <see cref="CI0Version"/> is null.
    /// </summary>
    public BuildContentInfo? BuildContentInfo => _buildContentInfo;

    /// <summary>
    /// Tests whether a new version can be associated to this commit.
    /// This prevents 2 incompatible versions to be carried by the same commit. 
    /// </summary>
    /// <param name="version">The new version.</param>
    /// <returns>The error message or null.</returns>
    public string? CanBearVersion( SVersion version )
    {
        // If this is a +fake version, then the new version must have the same Major.Minor.Patch: the
        // "+fake" declares ITS version to be produced here, not a subsequent one.
        if( IsFakeVersion )
        {
            if( Version.SameStableAs( version ) )
            {
                return null;
            }
            return $"""
                    Invalid version 'v{version}' in '{Repo.DisplayPath}'.
                    This version is not compatible with the fake 'v{Version}'.
                    """;
        }

        // If this Version is +deprecated, we refuse to generate any version from it.
        var deprecated = CheckDeprecatedVersion();
        if( deprecated != null ) return deprecated;

        // Interesting case here: the same commit must produce 2 different versions (allowing this directly
        // would require the TagCommitsBySha to be a Dictionary<string,List<TagCommit>>).
        //
        // There is only 2 cases where it makes sense to produce 2 versions from the same commit:
        // - When a CI version (resp. prerelease) has been created and, without any change in the code, a
        //   non-CI (resp. stable or "less prerelease") version must be produced.
        //   This is quite rare as it implies that no dependency updates must be made in the code: this scenario
        //   applies to "rank 0" repositories that have no dependencies to any other repositories in the stack (no
        //   upstream repositories).
        //   => This must be handled by the caller. Here we reject this case.
        //      A dedicated empty commit point must be created (with no change from its parent) to carry the "more stable" version
        //      or, if it is a "local/" version, it could be "DestroyLocalRelease" before the build.
        // 
        // - The "--ci.0" version that is a CI version produced from the non-CI commit is a mirror of the previous case:
        //   here also it implies that no dependency updates must be made in the code: this scenario
        //   applies to "rank 0" repositories that have no dependencies to any other repositories in the stack (no
        //   upstream repositories).
        //   However we handle this without the empty commit in order to have a true 0-based commit depth for CI builds. 
        //

        // Then, there is the "rolling local build" case: if this version is a local one with the same branch name as the
        // new one, then it's fine: this previous version will be destroyed (ApplyReleaseBuildTag calls DestroyLocalReleases).
        bool rollingLocal = IsBuildingOrLocal && Version.BranchName == version.BranchName;

        Throw.DebugAssert( "The IsFakeVersion case has been handled above.", !IsOrHasFakeVersion || FakeVersion != null );
        Throw.DebugAssert( "(HasFakeVersion => IsLocal) <=> (!IsLocal => !HasFakeVersion)", FakeVersion == null || IsBuildingOrLocal );
        // The --ci.0 case implies that the versions have the same branch name (the rolling local build above generalizes it),
        // but here we save the case where this Version is published.
        //
        // A "ci.0" is by definition produced on its base's own commit ("a true 0-based commit depth" - see the
        // note above), so that commit can bear it.
        //
        // The relation MUST be the one VersionTagPlugin.Create recognizes when it reads the "ci.0" tags back:
        // the base is SetCINumber( -1, impactStablePatchNumber: true ) of the "ci.0", on the same commit. That
        // maps '0.3.4--ci.0' back to '0.3.3' and '0.3.4-romeo.0.ci.0' back to '0.3.4-romeo.0': a "ci.0" is on the
        // branch of its base. A looser relation (IsPreviousVersionNumbersOf, that ignores the prerelease) once
        // accepted a '1.0.1-juliet.0.ci.0' on the 'v1.0.0' commit: the tag was written, then found baseless
        // at the next read, hence removable, and AutoFixRemovableTag deleted it - the "juliet" branch lost its
        // only version and every consumer fell back to the stable one.
        // Such a first build of a branch on another branch's version gets its own (empty) commit instead:
        // RequiresNewCommit answers true and the roadmap computes a "ci.1".
        bool validCI0 = !IsBuildingOrLocal
                        && ((version.CINumber == 0 && version.SetCINumber( -1, impactStablePatchNumber: true ) == Version)
                            || (Version.CINumber == 0 && Version.SetCINumber( -1, impactStablePatchNumber: true ) == version));

        // rollingLocal requires IsBuildingOrLocal and validCI0 requires !IsBuildingOrLocal: they are mutually
        // exclusive. Only when NEITHER applies is the version refused (this was a "||" - hence always true - test).
        if( !rollingLocal && !validCI0 )
        {
            return $"""
                    Invalid build commit '{Sha.AsSpan( 0, 7 )} {Commit.MessageShort}' for version 'v{version}' in '{Repo.DisplayPath}'.
                    This commit has already released the version 'v{Version}' on {Commit.Committer.When}.

                    The same commit cannot produce 2 different versions.
                    """;
        }
        return null;
    }


    /// <summary>
    /// Applies <see cref="BuildResult.CommitBuilding(Repo, Tag, SVersion)"/> on (<see cref="CI0VersionTag"/>,<see cref="CI0Version"/>)
    /// or (<see cref="Tag"/>,<see cref="Version"/>).
    /// </summary>
    /// <param name="ci0Tag">Whether the ci.0 version is concerned.</param>
    /// <returns>The updated tag in the repository and the version.</returns>
    public (Tag,SVersion) CommitBuilding( bool ci0Tag )
    {
        if( ci0Tag )
        {
            Throw.CheckState( _ci0Tag != null && _ci0Version != null );
            return (_ci0Tag, _ci0Version) = BuildResult.CommitBuilding( _versionRepoInfo.Repo, _ci0Tag, _ci0Version );
        }
        return (_tag, _version) = BuildResult.CommitBuilding( _versionRepoInfo.Repo, _tag, _version );
    }

    /// <summary>
    /// TagCommits are first ordered by <see cref="Repo.Index"/> and then reverts the <see cref="SVersion.CompareTo(SVersion?)"/> result:
    /// we want the first <see cref="TagCommit"/> in <see cref="VersionTagInfo.LastStables"/> to be the latest one, not the oldest one.
    /// </summary>
    /// <param name="other">The other versioned tag commit.</param>
    /// <returns>The standard compare result.</returns>
    public int CompareTo( TagCommit? other )
    {
        if( other is null ) return 1;
        int cmp = Repo.Index.CompareTo( other.Repo.Index );
        return cmp != 0 ? cmp : -_version.CompareTo( other?._version );
    }

    /// <inheritdoc />
    public bool Equals( TagCommit? other ) => _versionRepoInfo == other?._versionRepoInfo && _version.Equals( other?._version );

    /// <inheritdoc />
    public override bool Equals( object? obj ) => Equals( obj as TagCommit );

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine( _versionRepoInfo, _version );

    /// <summary>
    /// Overridden to return the tag and referenced commit's sha.
    /// </summary>
    /// <returns></returns>
    public override string ToString() => $"Tag '{Repo.DisplayPath}/{_version.ParsedPrefix}{_version}' references Commit '{_sha}'";

    internal bool CheckDeprecatedVersion( IActivityMonitor monitor )
    {
        var msg = CheckDeprecatedVersion();
        if( msg != null )
        {
            monitor.Error( msg );
            return false;
        }
        return true;
    }

    internal string? CheckDeprecatedVersion()
    {
        Throw.DebugAssert( !IsFakeVersion );
        return IsDeprecatedVersion
                ? $"""
                        The version '{Version.ParsedText}' in '{Repo.DisplayPath}' is deprecated (on '{Sha.AsSpan(0,7)} {Commit.MessageShort}' commit).

                        Deprecated versions should not be produced again.
                        """
                : null;
    }

    /// <summary>
    /// Attaches the "--ci.0+deprecated" tag of the release whose only published name is its "--ci.0" (its base is a
    /// "+fake"). When the release is dead, its "--ci.0" tag has been removed: the "+deprecated" one restores the
    /// <see cref="CI0Version"/> and the <see cref="BuildContentInfo"/>.
    /// </summary>
    /// <summary>
    /// Updates the deprecation once its "+deprecated" tag has been written.
    /// </summary>
    internal void UpdateDeprecation( Tag tag, DeprecatedTagInfo info )
    {
        _deprecatedInfo = info;
        _deprecatedTag = tag;
    }

    internal void AttachCI0Deprecation( Tag tag, SVersion ci0Version, DeprecatedTagInfo info )
    {
        Throw.DebugAssert( ci0Version.CINumber == 0 && !ci0Version.HasDeprecatedMetadata );
        if( _deprecatedInfo != null ) return;
        _deprecatedInfo = info;
        _deprecatedTag = tag;
        if( _ci0Version == null )
        {
            _ci0Version = ci0Version;
            _ci0Tag = tag;
        }
        _buildContentInfo ??= info.ContentInfo;
    }

    internal void ClearCI0VersionTag()
    {
        Throw.DebugAssert( _ci0Tag != null && _ci0Version != null );
        _ci0Version = null;
        _ci0Tag = null;
    }

    internal void SetCI0VersionTag( Tag tag, SVersion v )
    {
#if DEBUG
        var vParsed = SVersion.Parse( tag.FriendlyName, allowPrefix: true, mustBeCSVersion: true );
        Throw.DebugAssert( v == vParsed );
        Throw.DebugAssert( v.IsBuildingOrLocal() == vParsed.IsBuildingOrLocal() );
#endif
        Throw.DebugAssert( tag != null && tag.IsAnnotated && BuildContentInfo.TryParse( tag.Annotation.Message, out _ ) );
        Throw.DebugAssert( v.CINumber == 0
                            // On the +fake, or on the version that replaced it on its commit once built or published.
                            && ((v.SetCINumber( -1, impactStablePatchNumber: false ) == _version)
                                ||
                                (v.SetCINumber( -1, impactStablePatchNumber: true ) == _version && !IsOrHasFakeVersion)) );
        _ci0Tag = tag;
        _ci0Version = v;
        // If we have no content info (because we are a +fake), then we acquire the content info from the
        // --ci.0 tag.
        if( _buildContentInfo == null )
        {
            // This necessarily succeeds (DebugAssert above).
            _ = BuildContentInfo.TryParse( tag.Annotation.Message, out _buildContentInfo );
        }
    }

    internal void UpdateVersionTag( Tag t )
    {
        Throw.DebugAssert( t.IsAnnotated );
        _message = t.Annotation.Message;
        _tag = t;
        _buildContentInfo = null;
    }
}
