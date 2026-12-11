using CK.Core;
using CKli.Core;
using LibGit2Sharp;
using System.Collections.Generic;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// Tells whether a package of a release is a tombstone: the package published by a retired project, only to tell its
/// consumers that it is retired. The current instance of a package can't be deprecated, unless it is a tombstone.
/// <para>
/// This plugin doesn't know the projects: a plugin that does registers itself as the
/// <see cref="VersionTagPlugin.TombstoneDetector"/>.
/// </para>
/// </summary>
public interface ITombstoneDetector
{
    /// <summary>
    /// Gets whether the package produced by the release is a tombstone.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="release">The release that produced the package.</param>
    /// <param name="packageId">The package identifier.</param>
    /// <returns>True if the package is a tombstone.</returns>
    bool IsTombstone( IActivityMonitor monitor, TagCommit release, string packageId );

    /// <summary>
    /// Gets the packages produced by a commit of a repository that are tombstones.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository.</param>
    /// <param name="commit">The commit that produces the packages.</param>
    /// <param name="packageIds">The produced package identifiers.</param>
    /// <returns>The tombstones among the <paramref name="packageIds"/> (case insensitive).</returns>
    IReadOnlySet<string> GetTombstones( IActivityMonitor monitor, Repo repo, Commit commit, IEnumerable<string> packageIds );
}
