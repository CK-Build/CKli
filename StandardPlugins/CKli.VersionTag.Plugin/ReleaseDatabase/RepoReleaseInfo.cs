using CK.Core;
using CKli.ArtifactHandler.Plugin;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// Captures the information for the release of a <see cref="Repo"/> in a <see cref="Version"/>.
/// </summary>
[DebuggerDisplay( "{ToString(),nq}" )]
public sealed class RepoReleaseInfo : IEquatable<RepoReleaseInfo>
{
    readonly VersionTagPlugin.ReleaseDatabase _releaseDatabase;
    readonly RepoKey _repoKey;
    readonly BuildContentInfo _buildContentInfo;
    readonly List<RepoReleaseInfo> _directProducers;
    readonly HashSet<RepoReleaseInfo> _allProducers;
    IReadOnlyList<RepoReleaseInfo>? _directConsumers;
    internal HashSet<RepoReleaseInfo>? _allConsumers;

    internal RepoReleaseInfo( VersionTagPlugin.ReleaseDatabase releaseDatabase,
                              RepoKey repoKey,
                              BuildContentInfo buildContentInfo,
                              List<RepoReleaseInfo> directProducers,
                              HashSet<RepoReleaseInfo> allProducers )
    {
        _releaseDatabase = releaseDatabase;
        _repoKey = repoKey;
        _buildContentInfo = buildContentInfo;
        _directProducers = directProducers;
        _allProducers = allProducers;
    }

    /// <summary>
    /// Gets the released repository.
    /// </summary>
    public Repo Repo => _repoKey.Repo;

    /// <summary>
    /// Gets the released version.
    /// </summary>
    public SVersion Version => _repoKey.Version;

    /// <summary>
    /// Gets the TagCommit.
    /// </summary>
    public TagCommit TagCommit => _repoKey.TagCommit;

    /// <summary>
    /// Gets the Repo's release content (the necessarily not null <see cref="TagCommit.BuildContentInfo"/>
    /// because TagCommit is not a +fake).
    /// </summary>
    public BuildContentInfo Content => _buildContentInfo;

    /// <summary>
    /// Gets the direct producers of this release: the releases that produced a package it consumed and that are not
    /// themselves producers of another of these releases.
    /// </summary>
    public IReadOnlyList<RepoReleaseInfo> DirectProducers => _directProducers;

    /// <summary>
    /// Gets the closure of all producers of this release: the releases that produced a package it consumed and,
    /// recursively, their own producers.
    /// </summary>
    public IReadOnlySet<RepoReleaseInfo> AllProducers => _allProducers;

    /// <summary>
    /// Gets whether all <see cref="BuildContentInfo.Produced"/> NuGet packages are in "$Local/&lt;world name&gt;/NuGet"
    /// and all <see cref="BuildContentInfo.AssetFileNames"/> are in their folder.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="assetsFolder">
    /// Outputs the "$Local/&lt;world name&gt;/Assets/&lt;repo name&gt;/&lt;version&gt;" where artifacts are.
    /// This is <see cref="NormalizedPath.IsEmptyPath"/> if <see cref="BuildContentInfo.AssetFileNames"/> is empty.
    /// </param>
    /// <returns>True if all the assets are locally available.</returns>
    public bool HasAllLocalArtifacts( IActivityMonitor monitor, out NormalizedPath assetsFolder )
    {
        return _releaseDatabase.ArtifactHandlerPlugin.HasAllArtifacts( monitor, Repo, Version, Content, out assetsFolder );
    }

    /// <summary>
    /// Gets the direct consumers of this release.
    /// <para>
    /// This list is built on demand and cached.
    /// </para>
    /// </summary>
    /// <param name="monitor">The required monitor.</param>
    /// <returns>The list of direct consumers.</returns>
    public IReadOnlyList<RepoReleaseInfo> GetDirectConsumers( IActivityMonitor monitor )
    {
        return _directConsumers ??= _releaseDatabase.GetDirectConsumers( monitor, this );
    }

    /// <summary>
    /// Gets the direct consumers of some of the packages this release produced. This is not cached.
    /// </summary>
    /// <param name="monitor">The required monitor.</param>
    /// <param name="packages">The packages produced by this release. Empty for all of them.</param>
    /// <returns>The direct consumers of these packages.</returns>
    public IReadOnlyList<RepoReleaseInfo> GetDirectConsumers( IActivityMonitor monitor, ImmutableArray<string> packages )
    {
        return packages.IsDefaultOrEmpty
                ? GetDirectConsumers( monitor )
                : _releaseDatabase.GetDirectConsumers( monitor, this, packages );
    }

    /// <summary>
    /// Gets all consumers of this release.
    /// <para>
    /// This set is built on demand and cached.
    /// </para>
    /// </summary>
    /// <param name="monitor">The required monitor.</param>
    /// <returns>The set of all consumers.</returns>
    public IReadOnlySet<RepoReleaseInfo> GetAllConsumers( IActivityMonitor monitor )
    {
        return _allConsumers ??= _releaseDatabase.GetAllConsumers( monitor, this );
    }

    /// <summary>
    /// Overridden to return the Repo display path and the released version.
    /// The format is "Repo/v{Version}" that intentionally differs from the <see cref="PackageInstance.ToString()"/>.
    /// </summary>
    /// <returns>Repo display path/v{Released version}.</returns>
    public override string ToString() => $"{Repo.DisplayPath}/{Version.ParsedPrefix}v{Version}";

    public bool Equals( RepoReleaseInfo? other ) => other != null && _repoKey.Equals( other._repoKey );

    public override bool Equals( object? obj ) => Equals( obj as RepoReleaseInfo );

    public override int GetHashCode() => _repoKey.GetHashCode();
}
