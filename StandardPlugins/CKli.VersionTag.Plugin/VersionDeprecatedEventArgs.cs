using CK.Core;
using CKli.Core;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// Event raised by <see cref="VersionTagPlugin.VersionDeprecated"/> once a "ckli version deprecate" (or "ckli package deprecate") has
/// created or updated every "+deprecated" tag it implies and pushed them to the remotes: the deprecation
/// is public when a listener sees this.
/// <para>
/// A deprecation propagates. Deprecating a version deprecates every release that consumes it, transitively,
/// so a listener that mirrors the deprecation elsewhere must consider the whole <see cref="Releases"/> set
/// and not only the <see cref="Origin"/>. This is what <c>CKli.Publish.Plugin</c> does: it deprecates every
/// published profile that carries one of the <see cref="DeprecatedPackages"/>.
/// </para>
/// </summary>
public sealed class VersionDeprecatedEventArgs : WorldEventArgs
{
    readonly DeprecationEntry _deprecation;
    readonly ImmutableArray<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> _deprecated;

    internal VersionDeprecatedEventArgs( IActivityMonitor monitor,
                                         CKliEnv context,
                                         World world,
                                         DeprecationEntry deprecation,
                                         ImmutableArray<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> deprecated,
                                         bool isPreview = false )
        : base( monitor, context, world )
    {
        Throw.DebugAssert( !deprecated.IsDefaultOrEmpty );
        _deprecation = deprecation;
        _deprecated = deprecated;
        if( isPreview ) _previews = new List<string>();
    }

    readonly List<string>? _previews;

    /// <summary>
    /// Gets whether this is raised by <see cref="VersionTagPlugin.VersionDeprecationPreview"/>: a dry run, nothing
    /// has been written and a listener must change nothing. It describes what it would do with <see cref="AddPreview(string)"/>.
    /// </summary>
    public bool IsPreview => _previews != null;

    /// <summary>
    /// Describes what the listener would do (one line of the closing summary of the dry run).
    /// Throws when <see cref="IsPreview"/> is false.
    /// </summary>
    /// <param name="description">What the listener would do.</param>
    public void AddPreview( string description )
    {
        Throw.CheckState( IsPreview );
        Throw.CheckNotNullOrWhiteSpaceArgument( description );
        _previews!.Add( description );
    }

    internal List<string>? Previews => _previews;

    /// <summary>
    /// Gets the release the command named: the root of the deprecation. It is the first
    /// of the <see cref="Releases"/>.
    /// </summary>
    public RepoReleaseInfo Origin => _deprecated[0].Release;

    /// <summary>
    /// Gets the deprecation of the <see cref="Origin"/> that the command created or updated: its
    /// <see cref="DeprecationEntry.Reason"/> and the <see cref="DeprecationEntry.Expiration"/> date at
    /// which its packages must be unlisted or deleted from the feeds.
    /// </summary>
    public DeprecationEntry Deprecation => _deprecation;

    /// <summary>
    /// Gets whether the deprecation has expired: its packages must be unlisted or deleted from the feeds
    /// and the version tags are gone.
    /// <para>
    /// This is the <see cref="Deprecation"/>'s <see cref="DeprecationEntry.HasExpired"/> and it governs the
    /// whole propagation: a consumer the deprecation reaches is tagged with the origin's expiration, and an
    /// already deprecated consumer only ever keeps the earlier of the two. So an expired origin means every
    /// one of the <see cref="Releases"/> has expired. "--immediate" expires the deprecation at once.
    /// </para>
    /// </summary>
    public bool HasExpired => _deprecation.HasExpired;

    /// <summary>
    /// Gets every release that is now deprecated: the <see cref="Origin"/> first, then the consumers the
    /// deprecation propagated to.
    /// <para>
    /// A release the propagation reached but could not deprecate - it has no version tag any more, or a
    /// "+fake" one - is not here: the propagation stopped there and it was only warned about.
    /// </para>
    /// </summary>
    public IEnumerable<RepoReleaseInfo> Releases => _deprecated.Select( d => d.Release );

    /// <summary>
    /// Gets the <see cref="Releases"/> with the packages that have been deprecated in each of them: empty when
    /// the whole release is deprecated.
    /// </summary>
    public ImmutableArray<(RepoReleaseInfo Release, ImmutableArray<string> Packages)> DeprecatedReleases => _deprecated;

    /// <summary>
    /// Gets the deprecated package instances: the packages deprecated in each of the <see cref="Releases"/> (every
    /// package it produced when the whole release is deprecated), in the version that release published.
    /// </summary>
    public IEnumerable<PackageInstance> DeprecatedPackages => _deprecated.SelectMany(
                                                                d => (d.Packages.IsDefaultOrEmpty ? d.Release.Content.Produced : d.Packages)
                                                                        .Select( p => new PackageInstance( p, d.Release.Version ) ) );
}
