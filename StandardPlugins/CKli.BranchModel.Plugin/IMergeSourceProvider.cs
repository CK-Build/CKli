using CK.Core;
using CKli.Core;
using LibGit2Sharp;
using System;
using System.Collections.Generic;

namespace CKli.BranchModel.Plugin;

/// <summary>
/// Provides what "ckli branch merge" merges when the source is not a branch of the branch model (a "fix/" branch or a
/// fix version for instance): see <see cref="BranchModelPlugin.MergeBranch"/>.
/// </summary>
public interface IMergeSourceProvider
{
    /// <summary>
    /// Gets the source in one of the repositories the command applies to.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository.</param>
    /// <param name="source">Outputs the source or null when the source doesn't exist in this repository.</param>
    /// <returns>True on success (including a null source), false on error.</returns>
    bool TryGetSource( IActivityMonitor monitor, Repo repo, out MergeSource? source );

    /// <summary>
    /// Gets the repositories that must be merged with <paramref name="repo"/>: the ones that produce the versions that
    /// its <paramref name="source"/> consumes and that the target branch must not reference (or doesn't contain).
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="repo">The repository.</param>
    /// <param name="source">The source in the repository.</param>
    /// <param name="getTargetTip">
    /// Gets the current tip of the target branch in a repository (the commit it would be created at when it doesn't
    /// exist), null on error.
    /// </param>
    /// <param name="upstreams">Outputs the direct upstreams and what must be merged in each of them.</param>
    /// <returns>True on success, false on error.</returns>
    bool TryGetUpstreams( IActivityMonitor monitor,
                          Repo repo,
                          MergeSource source,
                          Func<Repo, Commit?> getTargetTip,
                          out IReadOnlyList<(Repo Repo, MergeSource Source)> upstreams );
}
