using LibGit2Sharp;

namespace CKli.BranchModel.Plugin;

/// <summary>
/// What "ckli branch merge" merges in a repository (see <see cref="IMergeSourceProvider"/>).
/// </summary>
/// <param name="Commit">The commit to merge.</param>
/// <param name="Name">What is merged, for the merge commit message "Merged {Name}." ("branch 'X'" or "version 'vX.Y.Z'").</param>
/// <param name="Branch">The branch whose tip is the <paramref name="Commit"/>, null when the commit is not merged through a branch.</param>
public sealed record MergeSource( Commit Commit, string Name, Branch? Branch = null );
